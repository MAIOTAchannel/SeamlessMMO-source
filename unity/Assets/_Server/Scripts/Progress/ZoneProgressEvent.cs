using System;
using System.IO;
using System.Text;

namespace Seamless.ZoneProgress
{
    public enum ZoneProgressEventKind : byte
    {
        EnemyKilled = 1,
        ZoneVisited = 2
    }

    /// <summary>Immutable, placement-scoped progress event. Its encoded bytes are the replay payload.</summary>
    public sealed class ZoneProgressEvent
    {
        public const int ProtocolVersion = 2;

        internal ZoneProgressEvent(string eventId, ZoneProgressEventKind eventKind, string userId, long sessionEpoch,
            string placementId, long eventSequence, string zoneId, string transferId, string enemyId)
        {
            EventId = eventId;
            EventKind = eventKind;
            UserId = userId;
            SessionEpoch = sessionEpoch;
            PlacementId = placementId;
            EventSequence = eventSequence;
            ZoneId = zoneId;
            TransferId = transferId;
            EnemyId = enemyId;
        }

        public string EventId { get; private set; }
        public ZoneProgressEventKind EventKind { get; private set; }
        public string UserId { get; private set; }
        public long SessionEpoch { get; private set; }
        public string PlacementId { get; private set; }
        public long EventSequence { get; private set; }
        public string ZoneId { get; private set; }
        public string TransferId { get; private set; }
        public string EnemyId { get; private set; }
    }

    /// <summary>A draft deliberately has no event id or sequence until durable commit.</summary>
    public sealed class ZoneEventDraft
    {
        private ZoneEventDraft(ZoneProgressEventKind kind, string enemyId, string transferId)
        {
            EventKind = kind;
            EnemyId = enemyId ?? string.Empty;
            TransferId = transferId ?? string.Empty;
        }

        public ZoneProgressEventKind EventKind { get; private set; }
        public string EnemyId { get; private set; }
        public string TransferId { get; private set; }

        public static ZoneEventDraft EnemyKilled(string enemyId)
        {
            ZoneProgressEventCodec.ValidateText(enemyId, 128, "Enemy id");
            return new ZoneEventDraft(ZoneProgressEventKind.EnemyKilled, enemyId, string.Empty);
        }

        public static ZoneEventDraft ZoneVisited(string transferId)
        {
            return new ZoneEventDraft(ZoneProgressEventKind.ZoneVisited, string.Empty, transferId);
        }
    }

    public interface IZoneOutboxUuidSource
    {
        string NewCanonicalUuid();
    }

    internal sealed class SystemZoneOutboxUuidSource : IZoneOutboxUuidSource
    {
        public string NewCanonicalUuid() { return Guid.NewGuid().ToString("D"); }
    }

    /// <summary>Canonical binary codec. It intentionally is not a Progress HTTP wire-format change.</summary>
    public static class ZoneProgressEventCodec
    {
        private const int Magic = 0x5A504556; // ZPEV
        private const byte FormatVersion = 1;
        public const int MaxEncodedBytes = 32 * 1024;
        private const int MaxUserOrZoneBytes = 128;
        private const int MaxEnemyBytes = 128;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        public static byte[] Encode(ZoneProgressEvent value)
        {
            if (value == null) throw new ArgumentNullException(nameof(value));
            Validate(value);
            using (MemoryStream stream = new MemoryStream())
            {
                WriteInt32(stream, Magic);
                stream.WriteByte(FormatVersion);
                WriteInt32(stream, ZoneProgressEvent.ProtocolVersion);
                stream.WriteByte((byte)value.EventKind);
                WriteString(stream, value.EventId);
                WriteString(stream, value.UserId);
                WriteInt64(stream, value.SessionEpoch);
                WriteString(stream, value.PlacementId);
                WriteInt64(stream, value.EventSequence);
                WriteString(stream, value.ZoneId);
                WriteString(stream, value.TransferId);
                WriteString(stream, value.EnemyId);
                if (stream.Length > MaxEncodedBytes) throw new InvalidDataException("Progress event payload exceeds its bound.");
                return stream.ToArray();
            }
        }

        public static ZoneProgressEvent Decode(byte[] bytes)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            if (bytes.Length == 0 || bytes.Length > MaxEncodedBytes) throw new InvalidDataException("Invalid progress payload length.");
            using (MemoryStream stream = new MemoryStream(bytes, false))
            {
                if (ReadInt32(stream) != Magic || ReadByte(stream) != FormatVersion || ReadInt32(stream) != ZoneProgressEvent.ProtocolVersion)
                    throw new InvalidDataException("Unsupported progress event payload.");
                byte kind = ReadByte(stream);
                if (kind != (byte)ZoneProgressEventKind.EnemyKilled && kind != (byte)ZoneProgressEventKind.ZoneVisited)
                    throw new InvalidDataException("Unknown progress event kind.");
                ZoneProgressEvent value = new ZoneProgressEvent(ReadString(stream, 36), (ZoneProgressEventKind)kind,
                    ReadString(stream, MaxUserOrZoneBytes), ReadInt64(stream), ReadString(stream, 36), ReadInt64(stream),
                    ReadString(stream, MaxUserOrZoneBytes), ReadString(stream, 36), ReadString(stream, MaxEnemyBytes));
                if (stream.Position != stream.Length) throw new InvalidDataException("Progress payload has trailing bytes.");
                Validate(value);
                byte[] canonical = Encode(value);
                if (!ByteEquals(bytes, canonical)) throw new InvalidDataException("Progress payload is not canonical.");
                return value;
            }
        }

        internal static ZoneProgressEvent Create(ZoneOutboxIdentity identity, ZoneEventDraft draft, string eventId, long sequence)
        {
            if (identity == null || draft == null) throw new ArgumentNullException(identity == null ? nameof(identity) : nameof(draft));
            string transferId = draft.EventKind == ZoneProgressEventKind.ZoneVisited ? CanonicalUuid(draft.TransferId) : string.Empty;
            string id = draft.EventKind == ZoneProgressEventKind.ZoneVisited ? transferId : CanonicalUuid(eventId);
            return new ZoneProgressEvent(id, draft.EventKind, identity.UserId, identity.SessionEpoch, identity.PlacementId,
                sequence, identity.ZoneId, transferId, draft.EventKind == ZoneProgressEventKind.EnemyKilled ? draft.EnemyId : string.Empty);
        }

        internal static string CanonicalUuid(string value)
        {
            Guid guid;
            if (string.IsNullOrEmpty(value) || !Guid.TryParseExact(value, "D", out guid) || !string.Equals(value, guid.ToString("D"), StringComparison.Ordinal))
                throw new ArgumentException("UUID must be canonical lower-case D format.", nameof(value));
            return value;
        }

        internal static void Validate(ZoneProgressEvent value)
        {
            if (value.EventKind != ZoneProgressEventKind.EnemyKilled && value.EventKind != ZoneProgressEventKind.ZoneVisited) throw new ArgumentException("Invalid event kind.");
            CanonicalUuid(value.EventId); CanonicalUuid(value.PlacementId);
            ValidateText(value.UserId, MaxUserOrZoneBytes, "User id"); ValidateText(value.ZoneId, MaxUserOrZoneBytes, "Zone id");
            if (value.SessionEpoch <= 0 || value.EventSequence <= 0) throw new ArgumentException("Epoch and sequence must be positive.");
            if (value.EventKind == ZoneProgressEventKind.EnemyKilled)
            {
                ValidateText(value.EnemyId, MaxEnemyBytes, "Enemy id");
                if (value.TransferId != string.Empty) throw new ArgumentException("Enemy event cannot contain a transfer id.");
            }
            else
            {
                if (value.EnemyId != string.Empty) throw new ArgumentException("Visit event cannot contain an enemy id.");
                if (!string.Equals(value.EventId, CanonicalUuid(value.TransferId), StringComparison.Ordinal)) throw new ArgumentException("Visit event id must equal transfer id.");
            }
        }

        internal static void ValidateText(string value, int maxBytes, string name)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException(name + " is invalid.");
            try { if (Utf8.GetByteCount(value) > maxBytes) throw new ArgumentException(name + " is invalid."); }
            catch (EncoderFallbackException exception) { throw new ArgumentException(name + " is invalid.", exception); }
        }

        internal static void WriteInt32(Stream stream, int value) { for (int i = 3; i >= 0; i--) stream.WriteByte((byte)(value >> (i * 8))); }
        internal static void WriteInt64(Stream stream, long value) { unchecked { for (int i = 7; i >= 0; i--) stream.WriteByte((byte)(value >> (i * 8))); } }
        internal static int ReadInt32(Stream stream) { int a = ReadByte(stream), b = ReadByte(stream), c = ReadByte(stream), d = ReadByte(stream); return (a << 24) | (b << 16) | (c << 8) | d; }
        internal static long ReadInt64(Stream stream) { long result = 0; for (int i = 0; i < 8; i++) result = (result << 8) | ReadByte(stream); return result; }
        internal static byte ReadByte(Stream stream) { int result = stream.ReadByte(); if (result < 0) throw new EndOfStreamException(); return (byte)result; }
        internal static void WriteString(Stream stream, string value) { byte[] bytes; try { bytes = Utf8.GetBytes(value); } catch (EncoderFallbackException exception) { throw new ArgumentException("String is not valid UTF-8 input.", exception); } WriteInt32(stream, bytes.Length); stream.Write(bytes, 0, bytes.Length); }
        internal static string ReadString(Stream stream, int maxBytes)
        {
            int length = ReadInt32(stream); if (length < 0 || length > maxBytes || length > stream.Length - stream.Position) throw new InvalidDataException("Invalid string length.");
            byte[] data = new byte[length]; ReadExactly(stream, data, 0, length);
            string value; try { value = Utf8.GetString(data); } catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid UTF-8.", e); }
            if (!ByteEquals(data, Utf8.GetBytes(value))) throw new InvalidDataException("Non-canonical UTF-8.");
            return value;
        }
        internal static void ReadExactly(Stream stream, byte[] buffer, int offset, int count) { while (count > 0) { int read = stream.Read(buffer, offset, count); if (read <= 0) throw new EndOfStreamException(); offset += read; count -= read; } }
        internal static bool ByteEquals(byte[] left, byte[] right) { if (left.Length != right.Length) return false; for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false; return true; }
    }
}
