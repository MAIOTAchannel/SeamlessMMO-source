using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

internal sealed record ZoneOutboxLeaseIdentity(string ZoneId, long RuntimeGeneration, string UserId, long SessionEpoch, string PlacementId)
{
    public void Validate()
    {
        if (!ZoneOutboxLeaseValidation.Text(ZoneId) || RuntimeGeneration is <= 0 or > ZoneOutboxLeaseValidation.MaximumRuntimeGeneration || !ZoneOutboxLeaseValidation.Text(UserId) || SessionEpoch <= 0 ||
            !Guid.TryParseExact(PlacementId, "D", out _)) throw new ArgumentException("Invalid outbox identity.");
    }
    public string CanonicalPlacementId => Guid.ParseExact(PlacementId, "D").ToString("D").ToLowerInvariant();
}

internal enum ZoneOutboxLeaseMode { Active, Recovery }
internal enum ZoneOutboxLeaseResult { Acquired, Replay, Conflict, NotLive, Invalid, Unavailable, Fenced }
internal enum ZoneOutboxLeaseValidationResult { Valid, Invalid, Unavailable }
internal sealed record ZoneOutboxLease(string HolderId, string RequestId, ZoneOutboxLeaseIdentity Identity, ZoneOutboxLeaseMode Mode, long FencingToken, DateTime ExpiresUtc);

internal interface IZoneOutboxLeaseStore
{
    ZoneOutboxLeaseResult Acquire(string holderId, string requestId, ZoneOutboxLeaseIdentity identity, ZoneOutboxLeaseMode mode, TimeSpan ttl, out ZoneOutboxLease? lease);
    bool Renew(ZoneOutboxLease lease, TimeSpan ttl, out ZoneOutboxLease? renewed);
    bool Release(ZoneOutboxLease lease);
    ZoneOutboxLeaseValidationResult Validate(ZoneOutboxLease lease, out DateTime expiresUtc);
}

internal static class ZoneOutboxLeaseValidation
{
    internal const long MaximumRuntimeGeneration = 9_000_000_000_000L;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static void Request(string holderId, string requestId, ZoneOutboxLeaseIdentity identity, ZoneOutboxLeaseMode mode, TimeSpan ttl)
    {
        if (!Guid.TryParseExact(holderId, "N", out _) || !Guid.TryParseExact(requestId, "N", out _) || !Enum.IsDefined(mode) || ttl <= TimeSpan.Zero || ttl > TimeSpan.FromHours(1))
            throw new ArgumentException("Invalid outbox lease request.");
        identity.Validate();
    }
    internal static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    internal static string IdentityField(ZoneOutboxLeaseIdentity identity)
    {
        identity.Validate();
        using MemoryStream stream = new();
        WriteText(stream, identity.ZoneId); WriteInt64(stream, identity.RuntimeGeneration);
        WriteText(stream, identity.UserId); WriteInt64(stream, identity.SessionEpoch); WriteText(stream, identity.CanonicalPlacementId);
        using SHA256 hash = SHA256.Create(); byte[] digest = hash.ComputeHash(stream.ToArray());
        StringBuilder result = new("i:", 66);
        for (int i = 0; i < digest.Length; i++) result.Append(digest[i].ToString("x2", CultureInfo.InvariantCulture));
        return result.ToString();
    }
    internal static bool Text(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.IndexOf('\ufffd') >= 0) return false;
        try { return Utf8.GetByteCount(value) <= 128; }
        catch (EncoderFallbackException) { return false; }
    }
    private static void WriteText(Stream stream, string value) { byte[] bytes = Utf8.GetBytes(value); WriteInt32(stream, bytes.Length); stream.Write(bytes, 0, bytes.Length); }
    private static void WriteInt32(Stream stream, int value) { for (int shift = 24; shift >= 0; shift -= 8) stream.WriteByte((byte)(value >> shift)); }
    private static void WriteInt64(Stream stream, long value) { for (int shift = 56; shift >= 0; shift -= 8) stream.WriteByte((byte)(value >> shift)); }
}
