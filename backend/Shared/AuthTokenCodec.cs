using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Backend.Shared
{
    /// <summary>Auth token が表す署名済み形式です。</summary>
    public enum AuthTokenVersion
    {
        V1 = 1,
        V2 = 2,
        V3 = 3,
    }

    /// <summary>
    /// 署名検証済み Auth token の claims です。v1/v2 の <see cref="AuthSessionId"/> は
    /// <see cref="Guid.Empty"/> であり、remote-progress 用の stable identity としては使えません。
    /// </summary>
    public readonly record struct AuthTokenClaims(
        AuthTokenVersion Version,
        string UserId,
        string DisplayName,
        Guid AuthSessionId,
        DateTimeOffset IssuedAtUtc,
        DateTimeOffset ExpiresAtUtc)
    {
        /// <summary>v3 の non-empty canonical AuthSessionId を持つときだけ true です。</summary>
        public bool HasStableAuthSessionId => Version == AuthTokenVersion.V3 && AuthSessionId != Guid.Empty;
    }

    /// <summary>
    /// HMAC-SHA256 署名付き authToken の発行と検証です。
    /// AuthServer が発行し、Gateway が共有秘密でステートレスに検証します。
    /// v1: <c>userId|issuedUnix|expiresUnix</c>、v2: <c>userId|displayName|issuedUnix|expiresUnix</c>。
    /// v3 は <c>userId|displayName|authSessionId(D)|issuedUnix|expiresUnix</c> を持ち、
    /// version 文字列も含めて署名します。
    /// </summary>
    public static class AuthTokenCodec
    {
        private const string LegacyVersion = "v1";
        private const string DisplayNameVersion = "v2";
        private const string StableSessionVersion = "v3";
        private const char PayloadSeparator = '|';
        private const int MaxTokenLength = 2048;
        private const int MaxV3UserIdLength = 256;
        private const int MaxV3DisplayNameLength = 256;
        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        /// <summary>互換用の v1 token を発行します。</summary>
        public static string Issue(string userId, DateTimeOffset issuedAtUtc, TimeSpan lifetime, string secret)
            => IssueCore(LegacyVersion, userId, string.Empty, Guid.Empty, issuedAtUtc, lifetime, secret);

        /// <summary>表示名を束縛した互換用の v2 token を発行します。</summary>
        public static string Issue(string userId, string displayName, DateTimeOffset issuedAtUtc, TimeSpan lifetime, string secret)
            => IssueCore(DisplayNameVersion, userId, displayName, Guid.Empty, issuedAtUtc, lifetime, secret);

        /// <summary>
        /// remote-progress 用の stable AuthSessionId を束縛した v3 token を発行します。
        /// 呼び出し側はログインまたは登録ごとに暗号学的乱数の UUID を渡します。
        /// </summary>
        public static string IssueV3(
            string userId,
            string displayName,
            Guid authSessionId,
            DateTimeOffset issuedAtUtc,
            TimeSpan lifetime,
            string secret)
        {
            if (authSessionId == Guid.Empty)
                throw new ArgumentException("authSessionId must not be empty.", nameof(authSessionId));
            if (lifetime <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(lifetime), "v3 token lifetime must be positive.");

            return IssueCore(StableSessionVersion, userId, displayName, authSessionId, issuedAtUtc, lifetime, secret);
        }

        private static string IssueCore(
            string version,
            string userId,
            string displayName,
            Guid authSessionId,
            DateTimeOffset issuedAtUtc,
            TimeSpan lifetime,
            string secret)
        {
            if (string.IsNullOrEmpty(userId) || userId.Contains(PayloadSeparator))
                throw new ArgumentException("userId must be non-empty and must not contain '|'.", nameof(userId));
            if (displayName is null || displayName.Contains(PayloadSeparator))
                throw new ArgumentException("displayName must not contain '|'.", nameof(displayName));
            if (version == StableSessionVersion &&
                (userId.Length > MaxV3UserIdLength || displayName.Length > MaxV3DisplayNameLength))
                throw new ArgumentOutOfRangeException(nameof(userId), "v3 token claims exceed their maximum length.");

            long issuedUnix = issuedAtUtc.ToUnixTimeSeconds();
            long expiresUnix = issuedAtUtc.Add(lifetime).ToUnixTimeSeconds();
            if (version == StableSessionVersion && expiresUnix <= issuedUnix)
                throw new ArgumentOutOfRangeException(nameof(lifetime), "v3 token lifetime must span at least one whole second.");
            string issuedText = issuedUnix.ToString(CultureInfo.InvariantCulture);
            string expiresText = expiresUnix.ToString(CultureInfo.InvariantCulture);
            string payload = version switch
            {
                LegacyVersion => $"{userId}{PayloadSeparator}{issuedText}{PayloadSeparator}{expiresText}",
                DisplayNameVersion => $"{userId}{PayloadSeparator}{displayName}{PayloadSeparator}{issuedText}{PayloadSeparator}{expiresText}",
                StableSessionVersion => $"{userId}{PayloadSeparator}{displayName}{PayloadSeparator}{authSessionId:D}{PayloadSeparator}{issuedText}{PayloadSeparator}{expiresText}",
                _ => throw new ArgumentOutOfRangeException(nameof(version)),
            };

            byte[] payloadBytes = StrictUtf8.GetBytes(payload);
            byte[] signature = version == StableSessionVersion
                ? ComputeV3Signature(version, payloadBytes, secret)
                : ComputeLegacySignature(payloadBytes, secret);
            string token = $"{version}.{ToBase64Url(payloadBytes)}.{ToBase64Url(signature)}";
            if (version == StableSessionVersion && token.Length > MaxTokenLength)
                throw new ArgumentOutOfRangeException(nameof(userId), "v3 token exceeds its maximum length.");

            return token;
        }

        /// <summary>互換 API: 検証済みユーザー ID と失効時刻だけを返します。</summary>
        public static bool TryValidate(
            string token,
            string secret,
            DateTimeOffset nowUtc,
            out string userId,
            out DateTimeOffset expiresAtUtc)
        {
            bool valid = TryValidate(token, secret, nowUtc, out AuthTokenClaims claims);
            userId = valid ? claims.UserId : string.Empty;
            expiresAtUtc = valid ? claims.ExpiresAtUtc : DateTimeOffset.MinValue;
            return valid;
        }

        /// <summary>互換 API: v1 は空表示名、v2/v3 は署名済み表示名を返します。</summary>
        public static bool TryValidate(
            string token,
            string secret,
            DateTimeOffset nowUtc,
            out string userId,
            out string displayName,
            out DateTimeOffset expiresAtUtc)
        {
            bool valid = TryValidate(token, secret, nowUtc, out AuthTokenClaims claims);
            userId = valid ? claims.UserId : string.Empty;
            displayName = valid ? claims.DisplayName : string.Empty;
            expiresAtUtc = valid ? claims.ExpiresAtUtc : DateTimeOffset.MinValue;
            return valid;
        }

        /// <summary>
        /// token の形式、version を含む署名、有効期限を検証します。
        /// v1/v2 は <see cref="AuthTokenClaims.AuthSessionId"/> が <see cref="Guid.Empty"/> です。
        /// </summary>
        public static bool TryValidate(
            string token,
            string secret,
            DateTimeOffset nowUtc,
            out AuthTokenClaims claims)
        {
            claims = default;
            if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength)
                return false;

            string[] parts = token.Split('.', StringSplitOptions.None);
            if (parts.Length != 3 || !TryGetVersion(parts[0], out AuthTokenVersion version))
                return false;

            byte[] payloadBytes;
            byte[] providedSignature;
            try
            {
                payloadBytes = FromBase64Url(parts[1], version == AuthTokenVersion.V3);
                providedSignature = FromBase64Url(parts[2], version == AuthTokenVersion.V3);
            }
            catch (FormatException)
            {
                return false;
            }

            byte[] expectedSignature = version == AuthTokenVersion.V3
                ? ComputeV3Signature(parts[0], payloadBytes, secret)
                : ComputeLegacySignature(payloadBytes, secret);
            if (providedSignature.Length != expectedSignature.Length ||
                !CryptographicOperations.FixedTimeEquals(providedSignature, expectedSignature))
                return false;

            string payload;
            try
            {
                payload = version == AuthTokenVersion.V3
                    ? StrictUtf8.GetString(payloadBytes)
                    : Encoding.UTF8.GetString(payloadBytes);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }

            string[] fields = payload.Split(PayloadSeparator, StringSplitOptions.None);
            int issuedIndex = version == AuthTokenVersion.V1 ? 1 : version == AuthTokenVersion.V2 ? 2 : 3;
            int expiresIndex = issuedIndex + 1;
            int expectedFields = version == AuthTokenVersion.V1 ? 3 : version == AuthTokenVersion.V2 ? 4 : 5;
            if (fields.Length != expectedFields || string.IsNullOrEmpty(fields[0]) ||
                (version == AuthTokenVersion.V3 &&
                 (fields[0].Length > MaxV3UserIdLength || fields[1].Length > MaxV3DisplayNameLength)) ||
                !TryParseUnixTime(fields[issuedIndex], version == AuthTokenVersion.V3, out long issuedUnix) ||
                !TryParseUnixTime(fields[expiresIndex], version == AuthTokenVersion.V3, out long expiresUnix))
                return false;

            Guid authSessionId = Guid.Empty;
            if (version == AuthTokenVersion.V3 &&
                (!Guid.TryParseExact(fields[2], "D", out authSessionId) ||
                 authSessionId == Guid.Empty ||
                 !string.Equals(authSessionId.ToString("D"), fields[2], StringComparison.Ordinal)))
                return false;

            DateTimeOffset issuedAtUtc;
            DateTimeOffset expiresAtUtc;
            try
            {
                issuedAtUtc = DateTimeOffset.FromUnixTimeSeconds(issuedUnix);
                expiresAtUtc = DateTimeOffset.FromUnixTimeSeconds(expiresUnix);
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }

            bool invalidOrder = version == AuthTokenVersion.V3
                ? issuedAtUtc >= expiresAtUtc
                : issuedAtUtc > expiresAtUtc;
            if (invalidOrder || nowUtc >= expiresAtUtc)
                return false;

            claims = new AuthTokenClaims(
                version,
                fields[0],
                version == AuthTokenVersion.V1 ? string.Empty : fields[1],
                authSessionId,
                issuedAtUtc,
                expiresAtUtc);
            return true;
        }

        private static bool TryGetVersion(string text, out AuthTokenVersion version)
        {
            version = text switch
            {
                LegacyVersion => AuthTokenVersion.V1,
                DisplayNameVersion => AuthTokenVersion.V2,
                StableSessionVersion => AuthTokenVersion.V3,
                _ => default,
            };
            return text is LegacyVersion or DisplayNameVersion or StableSessionVersion;
        }

        private static bool TryParseUnixTime(string text, bool requireCanonical, out long value)
        {
            if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
                return false;

            return !requireCanonical ||
                string.Equals(value.ToString(CultureInfo.InvariantCulture), text, StringComparison.Ordinal);
        }

        private static byte[] ComputeLegacySignature(byte[] payloadBytes, string secret)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            return hmac.ComputeHash(payloadBytes);
        }

        private static byte[] ComputeV3Signature(string version, byte[] payloadBytes, string secret)
        {
            byte[] versionBytes = StrictUtf8.GetBytes(version + ".");
            byte[] signedBytes = new byte[versionBytes.Length + payloadBytes.Length];
            Buffer.BlockCopy(versionBytes, 0, signedBytes, 0, versionBytes.Length);
            Buffer.BlockCopy(payloadBytes, 0, signedBytes, versionBytes.Length, payloadBytes.Length);
            using var hmac = new HMACSHA256(StrictUtf8.GetBytes(secret));
            return hmac.ComputeHash(signedBytes);
        }

        private static string ToBase64Url(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[] FromBase64Url(string text, bool requireUnpaddedBase64Url)
        {
            if (requireUnpaddedBase64Url &&
                (text.Length == 0 || text.Length % 4 == 1 || !IsUrlSafeBase64Ascii(text)))
                throw new FormatException("Invalid base64url value.");

            string base64 = text.Replace('-', '+').Replace('_', '/');
            switch (base64.Length % 4)
            {
                case 2: base64 += "=="; break;
                case 3: base64 += "="; break;
            }

            byte[] bytes = Convert.FromBase64String(base64);
            if (requireUnpaddedBase64Url &&
                !string.Equals(ToBase64Url(bytes), text, StringComparison.Ordinal))
                throw new FormatException("Non-canonical base64url value.");

            return bytes;
        }

        private static bool IsUrlSafeBase64Ascii(string text)
        {
            foreach (char character in text)
            {
                if (!((character is >= 'A' and <= 'Z') ||
                      (character is >= 'a' and <= 'z') ||
                      (character is >= '0' and <= '9') ||
                      character == '-' ||
                      character == '_'))
                    return false;
            }

            return true;
        }
    }
}
