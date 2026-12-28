using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.ZoneTransfer
{
    /// <summary>Read-only authority used to validate every transferred cooldown against the deployed catalog.</summary>
    public interface ITransferSkillCatalog
    {
        int MaximumTransferEntries { get; }
        int MaximumSkillIdUtf8Bytes { get; }
        IReadOnlyList<TransferSkillCatalogEntry> Entries { get; }
        bool TryGetMaximumCooldownMilliseconds(string skillId, out long maximumMilliseconds);
    }

    public readonly struct TransferSkillCatalogEntry
    {
        public TransferSkillCatalogEntry(string skillId, long maximumCooldownMilliseconds)
        {
            SkillId = skillId;
            MaximumCooldownMilliseconds = maximumCooldownMilliseconds;
        }

        public string SkillId { get; }
        public long MaximumCooldownMilliseconds { get; }
    }

    /// <summary>Defensive snapshot of the catalog artifact shared by Gateway and destination Zone.</summary>
    public sealed class TransferSkillCatalogSnapshot : ITransferSkillCatalog
    {
        private readonly Dictionary<string, long> _maximumBySkillId;
        private readonly ReadOnlyCollection<TransferSkillCatalogEntry> _entries;

        public TransferSkillCatalogSnapshot(IEnumerable<TransferSkillCatalogEntry> entries, int maximumTransferEntries = 256, int maximumSkillIdUtf8Bytes = 128)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            if (maximumTransferEntries <= 0 || maximumTransferEntries > 256) throw new ArgumentOutOfRangeException(nameof(maximumTransferEntries));
            if (maximumSkillIdUtf8Bytes <= 0 || maximumSkillIdUtf8Bytes > 128) throw new ArgumentOutOfRangeException(nameof(maximumSkillIdUtf8Bytes));
            _maximumBySkillId = new Dictionary<string, long>(StringComparer.Ordinal);
            TransferSkillCatalogEntry[] frozenEntries = entries.ToArray();
            foreach (TransferSkillCatalogEntry entry in frozenEntries)
            {
                if (!ZoneTransferSkillHandoffPayload.ValidText(entry.SkillId) || Encoding.UTF8.GetByteCount(entry.SkillId) > maximumSkillIdUtf8Bytes ||
                    entry.MaximumCooldownMilliseconds < 0 || entry.MaximumCooldownMilliseconds > ZoneTransferSkillHandoffPayload.MaximumCooldownMilliseconds ||
                    !_maximumBySkillId.TryAdd(entry.SkillId, entry.MaximumCooldownMilliseconds))
                    throw new ArgumentException("The transfer skill catalog contains an invalid or duplicate entry.", nameof(entries));
            }
            _entries = Array.AsReadOnly(frozenEntries);
            MaximumTransferEntries = Math.Min(maximumTransferEntries, _maximumBySkillId.Count);
            MaximumSkillIdUtf8Bytes = maximumSkillIdUtf8Bytes;
        }

        public int MaximumTransferEntries { get; }
        public int MaximumSkillIdUtf8Bytes { get; }
        public IReadOnlyList<TransferSkillCatalogEntry> Entries => _entries;
        public bool TryGetMaximumCooldownMilliseconds(string skillId, out long maximumMilliseconds)
            => _maximumBySkillId.TryGetValue(skillId ?? string.Empty, out maximumMilliseconds);
    }

    /// <summary>One immutable C2 admission identity used by a signed skill handoff.</summary>
    public sealed class ZoneTransferAdmissionTuple : IEquatable<ZoneTransferAdmissionTuple>
    {
        public ZoneTransferAdmissionTuple(int protocolVersion, string sessionId, string userId, string authSessionId, long sessionEpoch,
            long consumerEpoch, string consumerClaimId, string gatewayInstanceId, long routingOwnerFencingToken, string placementId,
            string zoneId, string zoneName, long zoneGeneration, string admissionAttemptId, string admissionPurpose, string transferId)
        {
            ProtocolVersion = protocolVersion; SessionId = sessionId; UserId = userId; AuthSessionId = authSessionId; SessionEpoch = sessionEpoch;
            ConsumerEpoch = consumerEpoch; ConsumerClaimId = consumerClaimId; GatewayInstanceId = gatewayInstanceId; RoutingOwnerFencingToken = routingOwnerFencingToken;
            PlacementId = placementId; ZoneId = zoneId; ZoneName = zoneName; ZoneGeneration = zoneGeneration; AdmissionAttemptId = admissionAttemptId;
            AdmissionPurpose = admissionPurpose; TransferId = transferId;
        }

        public int ProtocolVersion { get; }
        public string SessionId { get; }
        public string UserId { get; }
        public string AuthSessionId { get; }
        public long SessionEpoch { get; }
        public long ConsumerEpoch { get; }
        public string ConsumerClaimId { get; }
        public string GatewayInstanceId { get; }
        public long RoutingOwnerFencingToken { get; }
        public string PlacementId { get; }
        public string ZoneId { get; }
        public string ZoneName { get; }
        public long ZoneGeneration { get; }
        public string AdmissionAttemptId { get; }
        public string AdmissionPurpose { get; }
        public string TransferId { get; }

        public ZoneTransferAdmissionTuple Copy() => new(ProtocolVersion, SessionId, UserId, AuthSessionId, SessionEpoch, ConsumerEpoch,
            ConsumerClaimId, GatewayInstanceId, RoutingOwnerFencingToken, PlacementId, ZoneId, ZoneName, ZoneGeneration,
            AdmissionAttemptId, AdmissionPurpose, TransferId);
        public bool Equals(ZoneTransferAdmissionTuple? other) => other != null && ProtocolVersion == other.ProtocolVersion && SessionId == other.SessionId && UserId == other.UserId && AuthSessionId == other.AuthSessionId && SessionEpoch == other.SessionEpoch && ConsumerEpoch == other.ConsumerEpoch && ConsumerClaimId == other.ConsumerClaimId && GatewayInstanceId == other.GatewayInstanceId && RoutingOwnerFencingToken == other.RoutingOwnerFencingToken && PlacementId == other.PlacementId && ZoneId == other.ZoneId && ZoneName == other.ZoneName && ZoneGeneration == other.ZoneGeneration && AdmissionAttemptId == other.AdmissionAttemptId && AdmissionPurpose == other.AdmissionPurpose && TransferId == other.TransferId;
        public override bool Equals(object? obj) => Equals(obj as ZoneTransferAdmissionTuple);
        public override int GetHashCode() => HashCode.Combine(SessionId, UserId, PlacementId, ZoneId, ZoneGeneration, AdmissionAttemptId, TransferId);
    }

    public readonly struct ZoneTransferSkillCooldown : IEquatable<ZoneTransferSkillCooldown>
    {
        public ZoneTransferSkillCooldown(string skillId, long remainingMilliseconds) { SkillId = skillId; RemainingMilliseconds = remainingMilliseconds; }
        public string SkillId { get; }
        public long RemainingMilliseconds { get; }
        public bool Equals(ZoneTransferSkillCooldown other) => SkillId == other.SkillId && RemainingMilliseconds == other.RemainingMilliseconds;
        public override bool Equals(object? obj) => obj is ZoneTransferSkillCooldown other && Equals(other);
        public override int GetHashCode() => (SkillId == null ? 0 : SkillId.GetHashCode()) ^ RemainingMilliseconds.GetHashCode();
    }

    /// <summary>Versioned, signed, immutable transfer artifact. It deliberately contains no wall-clock deadline.</summary>
    public sealed class ZoneTransferSkillHandoffPayload
    {
        public const string Domain = "zone-transfer-skill-handoff-v1";
        public const int Version = 1;
        public const int MaximumCooldownMilliseconds = 3_600_000;

        public const int MaximumEncodedLength = 16 * 1024;
        private readonly ZoneTransferSkillCooldown[] _cooldowns;
        private readonly ReadOnlyCollection<ZoneTransferSkillCooldown> _cooldownView;

        public ZoneTransferSkillHandoffPayload(string handoffId, string transferId, ZoneTransferAdmissionTuple source,
            ZoneTransferAdmissionTuple destination, IEnumerable<ZoneTransferSkillCooldown> cooldowns)
        {
            HandoffId = handoffId; TransferId = transferId;
            Source = source?.Copy() ?? throw new ArgumentNullException(nameof(source));
            Destination = destination?.Copy() ?? throw new ArgumentNullException(nameof(destination));
            _cooldowns = cooldowns?.ToArray() ?? throw new ArgumentNullException(nameof(cooldowns));
            _cooldownView = Array.AsReadOnly(_cooldowns);
        }

        public string HandoffId { get; }
        public string TransferId { get; }
        public ZoneTransferAdmissionTuple Source { get; }
        public ZoneTransferAdmissionTuple Destination { get; }
        public IReadOnlyList<ZoneTransferSkillCooldown> Cooldowns => _cooldownView;

        public ZoneTransferSkillHandoffPayload Copy() => new(HandoffId, TransferId, Source, Destination, _cooldowns);

        public bool IsValid(out string reason)
        {
            if (!CanonicalGuid(HandoffId) || !CanonicalGuid(TransferId)) { reason = "InvalidHandoffIdentity"; return false; }
            if (!ValidTuple(Source) || !ValidTuple(Destination)) { reason = "InvalidAdmissionTuple"; return false; }
            if (!string.Equals(Destination.AdmissionPurpose, "Transfer", StringComparison.Ordinal) || !string.Equals(Destination.TransferId, TransferId, StringComparison.Ordinal)) { reason = "InvalidPreparedDestination"; return false; }
            if (!string.Equals(Source.SessionId, Destination.SessionId, StringComparison.Ordinal) || !string.Equals(Source.UserId, Destination.UserId, StringComparison.Ordinal) || !string.Equals(Source.AuthSessionId, Destination.AuthSessionId, StringComparison.Ordinal) || Source.SessionEpoch != Destination.SessionEpoch || Source.ConsumerEpoch != Destination.ConsumerEpoch || !string.Equals(Source.ConsumerClaimId, Destination.ConsumerClaimId, StringComparison.Ordinal) || !string.Equals(Source.GatewayInstanceId, Destination.GatewayInstanceId, StringComparison.Ordinal) || Source.RoutingOwnerFencingToken != Destination.RoutingOwnerFencingToken) { reason = "MismatchedBinding"; return false; }
            if (string.Equals(Source.PlacementId, Destination.PlacementId, StringComparison.Ordinal)) { reason = "SamePlacement"; return false; }
            if (Cooldowns == null || Cooldowns.Count > 256) { reason = "CooldownCount"; return false; }
            string previous = string.Empty;
            foreach (ZoneTransferSkillCooldown cooldown in Cooldowns)
            {
                if (!ValidText(cooldown.SkillId) || cooldown.RemainingMilliseconds < 0 || cooldown.RemainingMilliseconds > MaximumCooldownMilliseconds) { reason = "InvalidCooldown"; return false; }
                if (string.CompareOrdinal(previous, cooldown.SkillId) >= 0) { reason = "UnorderedCooldowns"; return false; }
                previous = cooldown.SkillId;
            }
            reason = string.Empty;
            return true;
        }

        public bool IsValid(ITransferSkillCatalog catalog, out string reason)
        {
            if (!IsValid(out reason)) return false;
            if (catalog == null) { reason = "MissingSkillCatalog"; return false; }
            if (Cooldowns.Count > catalog.MaximumTransferEntries) { reason = "CatalogCooldownCount"; return false; }
            foreach (ZoneTransferSkillCooldown cooldown in Cooldowns)
            {
                if (Encoding.UTF8.GetByteCount(cooldown.SkillId) > catalog.MaximumSkillIdUtf8Bytes ||
                    !catalog.TryGetMaximumCooldownMilliseconds(cooldown.SkillId, out long maximum) || cooldown.RemainingMilliseconds > maximum)
                { reason = "CatalogCooldown"; return false; }
            }
            reason = string.Empty;
            return true;
        }

        public byte[] CanonicalBytes()
        {
            if (!IsValid(out string reason)) throw new InvalidOperationException(reason);
            using var stream = new System.IO.MemoryStream();
            WriteString(stream, Domain); WriteInt32(stream, Version); WriteString(stream, HandoffId); WriteString(stream, TransferId);
            WriteTuple(stream, Source); WriteTuple(stream, Destination); WriteInt32(stream, Cooldowns.Count);
            foreach (ZoneTransferSkillCooldown cooldown in Cooldowns) { WriteString(stream, cooldown.SkillId); WriteInt64(stream, cooldown.RemainingMilliseconds); }
            return stream.ToArray();
        }

        public string PayloadHash() => LowerHex(Hash(CanonicalBytes()));
        public string EncodeBase64() => Convert.ToBase64String(CanonicalBytes());

        public static bool TryDecodeBase64(string encoded, out ZoneTransferSkillHandoffPayload? value)
        {
            value = null;
            if (string.IsNullOrEmpty(encoded) || encoded.Length > MaximumEncodedLength || encoded.Any(char.IsWhiteSpace)) return false;
            byte[] bytes;
            try { bytes = Convert.FromBase64String(encoded); }
            catch (FormatException) { return false; }
            if (!string.Equals(Convert.ToBase64String(bytes), encoded, StringComparison.Ordinal)) return false;
            try
            {
                int offset = 0;
                if (!string.Equals(ReadString(bytes, ref offset), Domain, StringComparison.Ordinal) || ReadInt32(bytes, ref offset) != Version) return false;
                string handoffId = ReadString(bytes, ref offset); string transferId = ReadString(bytes, ref offset);
                ZoneTransferAdmissionTuple source = ReadTuple(bytes, ref offset); ZoneTransferAdmissionTuple destination = ReadTuple(bytes, ref offset);
                int count = ReadInt32(bytes, ref offset);
                if (count < 0 || count > 256) return false;
                var cooldowns = new ZoneTransferSkillCooldown[count];
                for (int i = 0; i < count; i++) cooldowns[i] = new ZoneTransferSkillCooldown(ReadString(bytes, ref offset), ReadInt64(bytes, ref offset));
                if (offset != bytes.Length) return false;
                var decoded = new ZoneTransferSkillHandoffPayload(handoffId, transferId, source, destination, cooldowns);
                if (!decoded.IsValid(out _)) return false;
                if (!decoded.CanonicalBytes().AsSpan().SequenceEqual(bytes)) return false;
                value = decoded;
                return true;
            }
            catch (ArgumentException) { return false; }
            catch (OverflowException) { return false; }
            catch (IndexOutOfRangeException) { return false; }
        }

        public static bool ValidTuple(ZoneTransferAdmissionTuple? tuple) => tuple != null && tuple.ProtocolVersion == 2 && ValidText(tuple.SessionId) && ValidText(tuple.UserId) && CanonicalGuid(tuple.AuthSessionId) && tuple.SessionEpoch > 0 && tuple.ConsumerEpoch > 0 && CanonicalGuid(tuple.ConsumerClaimId) && ValidText(tuple.GatewayInstanceId) && tuple.RoutingOwnerFencingToken > 0 && CanonicalGuid(tuple.PlacementId) && CanonicalZoneManagerId(tuple.ZoneId) && ValidText(tuple.ZoneName) && tuple.ZoneGeneration > 0 && CanonicalGuid(tuple.AdmissionAttemptId) && ValidPurpose(tuple.AdmissionPurpose, tuple.TransferId);
        public static bool ValidPurpose(string purpose, string transferId) => purpose == "Initial" ? transferId == string.Empty : purpose == "Transfer" && CanonicalGuid(transferId);
        public static bool CanonicalGuid(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
        // ZoneManager が発番する zone id は "N" 形式。他の GUID（AuthSessionId, ConsumerClaimId, PlacementId,
        // AdmissionAttemptId, TransferId, HandoffId 等）は D 固定のまま CanonicalGuid を使う。
        public static bool CanonicalZoneManagerId(string? value) => CanonicalGuid(value) || (Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty && id.ToString("N") == value);
        internal static bool ValidText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            try { return new UTF8Encoding(false, true).GetByteCount(value) <= 128; }
            catch (EncoderFallbackException) { return false; }
        }
        private static byte[] Hash(byte[] bytes) { using (var hash = SHA256.Create()) return hash.ComputeHash(bytes); }
        internal static string LowerHex(byte[] bytes) { var builder = new StringBuilder(bytes.Length * 2); foreach (byte value in bytes) builder.Append(value.ToString("x2", CultureInfo.InvariantCulture)); return builder.ToString(); }
        private static void WriteTuple(System.IO.Stream stream, ZoneTransferAdmissionTuple tuple) { WriteInt32(stream, tuple.ProtocolVersion); WriteString(stream, tuple.SessionId); WriteString(stream, tuple.UserId); WriteString(stream, tuple.AuthSessionId); WriteInt64(stream, tuple.SessionEpoch); WriteInt64(stream, tuple.ConsumerEpoch); WriteString(stream, tuple.ConsumerClaimId); WriteString(stream, tuple.GatewayInstanceId); WriteInt64(stream, tuple.RoutingOwnerFencingToken); WriteString(stream, tuple.PlacementId); WriteString(stream, tuple.ZoneId); WriteString(stream, tuple.ZoneName); WriteInt64(stream, tuple.ZoneGeneration); WriteString(stream, tuple.AdmissionAttemptId); WriteString(stream, tuple.AdmissionPurpose); WriteString(stream, tuple.TransferId); }
        private static ZoneTransferAdmissionTuple ReadTuple(byte[] bytes, ref int offset) => new(ReadInt32(bytes, ref offset), ReadString(bytes, ref offset), ReadString(bytes, ref offset), ReadString(bytes, ref offset), ReadInt64(bytes, ref offset), ReadInt64(bytes, ref offset), ReadString(bytes, ref offset), ReadString(bytes, ref offset), ReadInt64(bytes, ref offset), ReadString(bytes, ref offset), ReadString(bytes, ref offset), ReadString(bytes, ref offset), ReadInt64(bytes, ref offset), ReadString(bytes, ref offset), ReadString(bytes, ref offset), ReadString(bytes, ref offset));
        private static void WriteString(System.IO.Stream stream, string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); WriteInt32(stream, bytes.Length); stream.Write(bytes, 0, bytes.Length); }
        private static string ReadString(byte[] bytes, ref int offset) { int length = ReadInt32(bytes, ref offset); if (length < 0 || length > 1024 || offset > bytes.Length - length) throw new ArgumentException(); string value = new UTF8Encoding(false, true).GetString(bytes, offset, length); offset += length; return value; }
        private static void WriteInt32(System.IO.Stream stream, int value) { Span<byte> bytes = stackalloc byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes, value); stream.Write(bytes); }
        private static int ReadInt32(byte[] bytes, ref int offset) { if (offset > bytes.Length - 4) throw new ArgumentException(); int value = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset, 4)); offset += 4; return value; }
        private static void WriteInt64(System.IO.Stream stream, long value) { Span<byte> bytes = stackalloc byte[8]; System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes, value); stream.Write(bytes); }
        private static long ReadInt64(byte[] bytes, ref int offset) { if (offset > bytes.Length - 8) throw new ArgumentException(); long value = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(offset, 8)); offset += 8; return value; }
    }

    public static class ZoneTransferHandoffSecret
    {
        private static readonly string[] KnownDefaults =
        {
            "MDEyMzQ1Njc4OTAxMjM0NTY3ODkwMTIzNDU2Nzg5MDE=",
            "YWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWE=",
            "MTExMTExMTExMTExMTExMTExMTExMTExMTExMTExMTE=",
            "Y2hhbmdlLW1lLWNoYW5nZS1tZS1jaGFuZ2UtbWUtMTI=",
        };
        public static bool TryDecode(string? value, out byte[] key)
        {
            key = Array.Empty<byte>();
            if (string.IsNullOrEmpty(value) || value.Length != 44 || value[43] != '=' || value.Any(char.IsWhiteSpace) || value.Take(43).Any(c => !AsciiAlphaNumeric(c) && c != '+' && c != '/')) return false;
            try { key = Convert.FromBase64String(value); }
            catch (FormatException) { key = Array.Empty<byte>(); return false; }
            if (key.Length != 32 || !string.Equals(Convert.ToBase64String(key), value, StringComparison.Ordinal) || key.All(b => b == 0)) { key = Array.Empty<byte>(); return false; }
            return true;
        }
        public static bool IsValidForRemoteV2(string? handoffSecret, IEnumerable<string?> existingSecrets)
        {
            if (existingSecrets == null || !TryDecode(handoffSecret, out byte[] key) || KnownDefaults.Any(x => FixedEqualsUtf8(handoffSecret!, x))) return false;
            foreach (string? existing in existingSecrets)
            {
                if (string.IsNullOrEmpty(existing)) continue;
                if (FixedEqualsUtf8(handoffSecret!, existing) || FixedEqualsBytes(key, Encoding.UTF8.GetBytes(existing))) return false;
                if (TryDecode(existing, out byte[] existingKey) && FixedEqualsBytes(key, existingKey)) return false;
            }
            return true;
        }
        public static string Sign(ZoneTransferSkillHandoffPayload payload, byte[] key) { using (var hmac = new HMACSHA256(key)) return ZoneTransferSkillHandoffPayload.LowerHex(hmac.ComputeHash(payload.CanonicalBytes())); }
        public static bool Verify(ZoneTransferSkillHandoffPayload payload, string? mac, byte[] key) => mac != null && mac.Length == 64 && mac.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')) && FixedEqualsUtf8(Sign(payload, key), mac);
        private static bool AsciiAlphaNumeric(char c) => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
        private static bool FixedEqualsUtf8(string a, string b) => FixedEqualsBytes(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
        private static bool FixedEqualsBytes(byte[] a, byte[] b) => a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public sealed class ZoneTransferSkillHandoffImportLedger
    {
        private sealed class Entry { public ZoneTransferSkillHandoffPayload Payload = null!; public string PayloadHash = string.Empty; public string Ack = string.Empty; public long ImportedMonotonicMilliseconds; }
        private readonly int _maximumEntries;
        private readonly TransferSkillCatalogSnapshot _catalog;
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        public ZoneTransferSkillHandoffImportLedger(int maximumEntries, ITransferSkillCatalog catalog)
        {
            if (maximumEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maximumEntries));
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            _catalog = new TransferSkillCatalogSnapshot(catalog.Entries, Math.Max(1, catalog.MaximumTransferEntries), catalog.MaximumSkillIdUtf8Bytes);
            _maximumEntries = maximumEntries;
        }
        public int Count => _entries.Count;
        public bool TryImport(ZoneTransferSkillHandoffPayload payload, string payloadHash, string authenticatedGatewayInstanceId, ZoneTransferAdmissionTuple preparedDestination, long nowMonotonicMilliseconds, out string acknowledgement)
        {
            acknowledgement = string.Empty;
            if (payload == null || !payload.IsValid(_catalog, out _) || !string.Equals(payload.PayloadHash(), payloadHash, StringComparison.Ordinal) || !string.Equals(payload.Destination.GatewayInstanceId, authenticatedGatewayInstanceId, StringComparison.Ordinal) || !payload.Destination.Equals(preparedDestination) || nowMonotonicMilliseconds < 0) return false;
            if (_entries.TryGetValue(payload.HandoffId, out Entry? existing)) { if (!string.Equals(existing.PayloadHash, payloadHash, StringComparison.Ordinal)) return false; acknowledgement = existing.Ack; return true; }
            if (_entries.Count >= _maximumEntries) return false;
            acknowledgement = BuildAcknowledgement(payload, payloadHash);
            _entries.Add(payload.HandoffId, new Entry { Payload = payload.Copy(), PayloadHash = payloadHash, Ack = acknowledgement, ImportedMonotonicMilliseconds = nowMonotonicMilliseconds });
            return true;
        }
        public bool TryGetForActivation(string handoffId, string payloadHash, ZoneTransferAdmissionTuple destination, long nowMonotonicMilliseconds, out IReadOnlyList<ZoneTransferSkillCooldown> cooldowns, out long importedMonotonicMilliseconds)
        {
            cooldowns = Array.Empty<ZoneTransferSkillCooldown>(); importedMonotonicMilliseconds = 0;
            if (!_entries.TryGetValue(handoffId, out Entry? entry) || !string.Equals(entry.PayloadHash, payloadHash, StringComparison.Ordinal) || !entry.Payload.Destination.Equals(destination) || nowMonotonicMilliseconds < entry.ImportedMonotonicMilliseconds) return false;
            cooldowns = entry.Payload.Cooldowns; importedMonotonicMilliseconds = entry.ImportedMonotonicMilliseconds;
            return true;
        }
        public bool TryAbort(string handoffId, string payloadHash, ZoneTransferAdmissionTuple destination) => _entries.TryGetValue(handoffId, out Entry? entry) && string.Equals(entry.PayloadHash, payloadHash, StringComparison.Ordinal) && entry.Payload.Destination.Equals(destination) && _entries.Remove(handoffId);
        // Called only after the exact destination placement has completed physical source
        // retirement and its local player leave. A session ID alone cannot release an import.
        public bool TryReleaseRetiredDestination(ZoneTransferAdmissionTuple destination)
        {
            if (destination == null) return false;
            Entry? match = null;
            foreach (Entry entry in _entries.Values)
            {
                if (!entry.Payload.Destination.Equals(destination)) continue;
                if (match != null) return false;
                match = entry;
            }
            return match != null && string.Equals(match.Payload.PayloadHash(), match.PayloadHash, StringComparison.Ordinal) &&
                TryAbort(match.Payload.HandoffId, match.PayloadHash, destination);
        }
        private static string BuildAcknowledgement(ZoneTransferSkillHandoffPayload payload, string hash) => payload.EncodeBase64() + "." + hash;
    }
}
