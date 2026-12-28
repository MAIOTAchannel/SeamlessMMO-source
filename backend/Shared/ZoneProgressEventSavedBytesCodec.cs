using System.Buffers.Binary;
using System.Text;

namespace Seamless.Progression;

/// <summary>Canonical reader for the immutable ZPEV journal payload shared by Gateway and Progress.</summary>
public static class ZoneProgressEventSavedBytesCodec
{
    public const int MinSavedBytes = 1;
    public const int MaxSavedBytes = 32 * 1024;
    private const int Magic = 0x5A504556;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static bool TryDecode(byte[]? savedBytes, out ProgressServerEventEnvelope envelope)
    {
        envelope = new ProgressServerEventEnvelope();
        if (savedBytes is null || savedBytes.Length is < MinSavedBytes or > MaxSavedBytes) return false;
        try
        {
            int offset = 0;
            if (ReadInt32(savedBytes, ref offset) != Magic || ReadByte(savedBytes, ref offset) != 1 ||
                ReadInt32(savedBytes, ref offset) != 2) return false;
            byte kind = ReadByte(savedBytes, ref offset);
            if (kind is not (1 or 2)) return false;
            string eventId = ReadString(savedBytes, ref offset, 36);
            string userId = ReadString(savedBytes, ref offset, 128);
            long sessionEpoch = ReadInt64(savedBytes, ref offset);
            string placementId = ReadString(savedBytes, ref offset, 36);
            long sequence = ReadInt64(savedBytes, ref offset);
            string zoneId = ReadString(savedBytes, ref offset, 128);
            string transferId = ReadString(savedBytes, ref offset, 36);
            string enemyId = ReadString(savedBytes, ref offset, 128);
            if (offset != savedBytes.Length || !CanonicalGuid(eventId) || !CanonicalGuid(placementId) ||
                !ValidText(userId, 128) || !ValidText(zoneId, 128) || sessionEpoch <= 0 || sequence <= 0) return false;
            if (kind == 1 && (!ValidText(enemyId, 128) || transferId.Length != 0)) return false;
            if (kind == 2 && (enemyId.Length != 0 || !CanonicalGuid(transferId) || transferId != eventId)) return false;
            envelope = new ProgressServerEventEnvelope
            {
                ProtocolVersion = 2, EventId = eventId, EventKind = kind == 1 ? "EnemyKilled" : "ZoneVisited",
                UserId = userId, SessionEpoch = sessionEpoch, PlacementId = placementId, EventSequence = sequence,
                ZoneId = zoneId, TransferId = transferId, EnemyId = enemyId,
            };
            return true;
        }
        catch (Exception exception) when (exception is EndOfStreamException or DecoderFallbackException or EncoderFallbackException or ArgumentOutOfRangeException)
        {
            envelope = new ProgressServerEventEnvelope();
            return false;
        }
    }

    private static int ReadInt32(byte[] source, ref int offset)
    { Require(source, offset, 4); int value = BinaryPrimitives.ReadInt32BigEndian(source.AsSpan(offset, 4)); offset += 4; return value; }
    private static long ReadInt64(byte[] source, ref int offset)
    { Require(source, offset, 8); long value = BinaryPrimitives.ReadInt64BigEndian(source.AsSpan(offset, 8)); offset += 8; return value; }
    private static byte ReadByte(byte[] source, ref int offset) { Require(source, offset, 1); return source[offset++]; }
    private static string ReadString(byte[] source, ref int offset, int maximum)
    {
        int length = ReadInt32(source, ref offset);
        if (length < 0 || length > maximum) throw new ArgumentOutOfRangeException();
        Require(source, offset, length);
        byte[] data = source.AsSpan(offset, length).ToArray(); offset += length;
        string text = Utf8.GetString(data);
        if (!data.AsSpan().SequenceEqual(Utf8.GetBytes(text))) throw new DecoderFallbackException();
        return text;
    }
    private static void Require(byte[] source, int offset, int count)
    { if (offset < 0 || count < 0 || source.Length - offset < count) throw new EndOfStreamException(); }
    private static bool CanonicalGuid(string text) => Guid.TryParseExact(text, "D", out Guid value) && value != Guid.Empty && value.ToString("D") == text;
    private static bool ValidText(string text, int maximum) => !string.IsNullOrWhiteSpace(text) && Utf8.GetByteCount(text) <= maximum;
}
