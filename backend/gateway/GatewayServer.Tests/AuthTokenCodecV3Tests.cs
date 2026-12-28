using System.Security.Cryptography;
using System.Text;
using Backend.Shared;

namespace GatewayServer.Tests;

public sealed class AuthTokenCodecV3Tests
{
    private const string Secret = "auth-session-v3-unit-test-secret";
    private static readonly DateTimeOffset IssuedAt = new(2026, 9, 11, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void V3_ValidationReturnsTheStableSignedSessionIdentity()
    {
        Guid authSessionId = Guid.Parse("12345678-1234-1234-1234-123456789abc");
        string token = AuthTokenCodec.IssueV3(
            "user-42", "Alice", authSessionId, IssuedAt, TimeSpan.FromHours(1), Secret);

        Assert.True(AuthTokenCodec.TryValidate(token, Secret, IssuedAt, out AuthTokenClaims claims));
        Assert.Equal(AuthTokenVersion.V3, claims.Version);
        Assert.Equal("user-42", claims.UserId);
        Assert.Equal("Alice", claims.DisplayName);
        Assert.Equal(authSessionId, claims.AuthSessionId);
        Assert.True(claims.HasStableAuthSessionId);

        Assert.True(AuthTokenCodec.TryValidate(token, Secret, IssuedAt, out AuthTokenClaims revalidatedClaims));
        Assert.Equal(claims.AuthSessionId, revalidatedClaims.AuthSessionId);

        // Gateway の既存呼び出しは引き続き user/displayName を取得できる。
        Assert.True(AuthTokenCodec.TryValidate(token, Secret, IssuedAt,
            out string userId, out string displayName, out _));
        Assert.Equal("user-42", userId);
        Assert.Equal("Alice", displayName);
        Assert.True(AuthTokenCodec.TryValidate(token, Secret, IssuedAt,
            out string compatibilityUserId, out DateTimeOffset compatibilityExpiresAtUtc));
        Assert.Equal("user-42", compatibilityUserId);
        Assert.Equal(claims.ExpiresAtUtc, compatibilityExpiresAtUtc);
    }

    [Fact]
    public void V3_EachIssueUsesItsOwnStableSessionIdentity()
    {
        string first = AuthTokenCodec.IssueV3(
            "user-42", "Alice", Guid.NewGuid(), IssuedAt, TimeSpan.FromHours(1), Secret);
        string second = AuthTokenCodec.IssueV3(
            "user-42", "Alice", Guid.NewGuid(), IssuedAt, TimeSpan.FromHours(1), Secret);

        Assert.True(AuthTokenCodec.TryValidate(first, Secret, IssuedAt, out AuthTokenClaims firstClaims));
        Assert.True(AuthTokenCodec.TryValidate(second, Secret, IssuedAt, out AuthTokenClaims secondClaims));
        Assert.NotEqual(firstClaims.AuthSessionId, secondClaims.AuthSessionId);
    }

    [Fact]
    public void V3_RejectsClaimsOrVersionTampering()
    {
        Guid authSessionId = Guid.Parse("12345678-1234-1234-1234-123456789abc");
        string token = AuthTokenCodec.IssueV3(
            "user-42", "Alice", authSessionId, IssuedAt, TimeSpan.FromHours(1), Secret);
        string[] parts = token.Split('.');

        Assert.False(AuthTokenCodec.TryValidate($"v2.{parts[1]}.{parts[2]}", Secret, IssuedAt, out _));

        long issuedUnix = IssuedAt.ToUnixTimeSeconds();
        long expiresUnix = IssuedAt.AddHours(1).ToUnixTimeSeconds();
        foreach (string alteredPayload in new[]
                 {
                     $"attacker|Alice|{authSessionId:D}|{issuedUnix}|{expiresUnix}",
                     $"user-42|Mallory|{authSessionId:D}|{issuedUnix}|{expiresUnix}",
                     $"user-42|Alice|{authSessionId:D}|{issuedUnix + 1}|{expiresUnix}",
                     $"user-42|Alice|{authSessionId:D}|{issuedUnix}|{expiresUnix + 1}",
                 })
        {
            Assert.False(AuthTokenCodec.TryValidate(
                $"v3.{ToBase64Url(Encoding.UTF8.GetBytes(alteredPayload))}.{parts[2]}", Secret, IssuedAt, out _));
        }

        // payload だけを署名した旧形式の HMAC は v3 の version-bound HMAC ではない。
        string legacyStyleSignature = ToBase64Url(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(DecodePayload(parts[1]))));
        Assert.False(AuthTokenCodec.TryValidate($"v3.{parts[1]}.{legacyStyleSignature}", Secret, IssuedAt, out _));
    }

    [Theory]
    [InlineData("12345678123412341234123456789abc")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("12345678-1234-1234-1234-123456789ABC")]
    public void V3_RejectsNonCanonicalOrEmptyAuthSessionIds(string authSessionId)
    {
        string token = CreateSignedV3Token(
            $"user-42|Alice|{authSessionId}|{IssuedAt.ToUnixTimeSeconds()}|{IssuedAt.AddHours(1).ToUnixTimeSeconds()}");

        Assert.False(AuthTokenCodec.TryValidate(token, Secret, IssuedAt, out _));
    }

    [Fact]
    public void V3_RejectsInvalidOrNonPositiveTimeRangesAndTheExpiryBoundary()
    {
        const string id = "12345678-1234-1234-1234-123456789abc";
        long issuedUnix = IssuedAt.ToUnixTimeSeconds();
        string equalTimes = CreateSignedV3Token($"user-42|Alice|{id}|{issuedUnix}|{issuedUnix}");
        string nonCanonicalTime = CreateSignedV3Token($"user-42|Alice|{id}|+{issuedUnix}|{issuedUnix + 60}");
        string valid = AuthTokenCodec.IssueV3(
            "user-42", "Alice", Guid.Parse(id), IssuedAt, TimeSpan.FromMinutes(1), Secret);

        Assert.False(AuthTokenCodec.TryValidate(equalTimes, Secret, IssuedAt, out _));
        Assert.False(AuthTokenCodec.TryValidate(nonCanonicalTime, Secret, IssuedAt, out _));
        Assert.True(AuthTokenCodec.TryValidate(valid, Secret, IssuedAt.AddSeconds(59), out _));
        Assert.False(AuthTokenCodec.TryValidate(valid, Secret, IssuedAt.AddMinutes(1), out _));
        Assert.Throws<ArgumentException>(() => AuthTokenCodec.IssueV3(
            "user-42", "Alice", Guid.Empty, IssuedAt, TimeSpan.FromMinutes(1), Secret));
        Assert.Throws<ArgumentOutOfRangeException>(() => AuthTokenCodec.IssueV3(
            "user-42", "Alice", Guid.Parse(id), IssuedAt, TimeSpan.Zero, Secret));
    }

    [Fact]
    public void LegacyTokensRemainExplicitlyWithoutStableSessionIdentity()
    {
        string v1 = AuthTokenCodec.Issue("user-42", IssuedAt, TimeSpan.FromHours(1), Secret);
        string v2 = AuthTokenCodec.Issue("user-42", "Alice", IssuedAt, TimeSpan.FromHours(1), Secret);

        Assert.True(AuthTokenCodec.TryValidate(v1, Secret, IssuedAt, out AuthTokenClaims v1Claims));
        Assert.True(AuthTokenCodec.TryValidate(v2, Secret, IssuedAt, out AuthTokenClaims v2Claims));
        Assert.Equal(AuthTokenVersion.V1, v1Claims.Version);
        Assert.Equal(AuthTokenVersion.V2, v2Claims.Version);
        Assert.Equal(Guid.Empty, v1Claims.AuthSessionId);
        Assert.Equal(Guid.Empty, v2Claims.AuthSessionId);
        Assert.False(v1Claims.HasStableAuthSessionId);
        Assert.False(v2Claims.HasStableAuthSessionId);
    }

    [Fact]
    public void V3_RejectsUnboundedClaimsAtIssueAndValidation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AuthTokenCodec.IssueV3(
            new string('u', 257), "Alice", Guid.NewGuid(), IssuedAt, TimeSpan.FromHours(1), Secret));

        string token = CreateSignedV3Token(
            $"{new string('u', 257)}|Alice|12345678-1234-1234-1234-123456789abc|{IssuedAt.ToUnixTimeSeconds()}|{IssuedAt.AddHours(1).ToUnixTimeSeconds()}");
        Assert.False(AuthTokenCodec.TryValidate(token, Secret, IssuedAt, out _));
    }

    [Fact]
    public void V3_RejectsOversizedOrNonCanonicalBase64UrlBeforeClaimsValidation()
    {
        Guid authSessionId = Guid.Parse("12345678-1234-1234-1234-123456789abc");
        string token = AuthTokenCodec.IssueV3(
            "user-42", "Alice", authSessionId, IssuedAt, TimeSpan.FromHours(1), Secret);
        string[] parts = token.Split('.');

        // Convert.FromBase64String ignores whitespace. v3 must reject it before the signature can validate.
        Assert.False(AuthTokenCodec.TryValidate($"v3.{parts[1]}    .{parts[2]}", Secret, IssuedAt, out _));
        Assert.False(AuthTokenCodec.TryValidate($"v3.+{parts[1]}.{parts[2]}", Secret, IssuedAt, out _));
        Assert.False(AuthTokenCodec.TryValidate($"v3./{parts[1]}.{parts[2]}", Secret, IssuedAt, out _));
        Assert.False(AuthTokenCodec.TryValidate(new string('x', 2049), Secret, IssuedAt, out _));
    }

    private static string CreateSignedV3Token(string payload)
    {
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payload);
        byte[] versionBytes = Encoding.UTF8.GetBytes("v3.");
        byte[] signedBytes = new byte[versionBytes.Length + payloadBytes.Length];
        Buffer.BlockCopy(versionBytes, 0, signedBytes, 0, versionBytes.Length);
        Buffer.BlockCopy(payloadBytes, 0, signedBytes, versionBytes.Length, payloadBytes.Length);
        byte[] signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), signedBytes);
        return $"v3.{ToBase64Url(payloadBytes)}.{ToBase64Url(signature)}";
    }

    private static string DecodePayload(string encoded)
    {
        string base64 = encoded.Replace('-', '+').Replace('_', '/');
        if (base64.Length % 4 == 2) base64 += "==";
        if (base64.Length % 4 == 3) base64 += "=";
        return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
    }

    private static string ToBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
