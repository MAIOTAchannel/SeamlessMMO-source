using System.Buffers.Binary;
using Seamless.Admin;
using Seamless.LifecycleRecovery;
using Seamless.Networking;
using Seamless.Progression;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;

static class AdditionalVectors
{
    internal const string Id = "11111111-2222-3333-4444-555555555555";
    internal const string Other = "abcdef01-0102-0304-0506-1234567890ab";

    internal static object Events()
    {
        var rows = new List<object>();
        foreach (string user in new[] { "user", "光🌿", "", "\u3000", new string('a', 128), new string('a', 129) })
        foreach (var kind in Enum.GetValues<ZoneProgressEventKind>())
        {
            var value = new ZoneProgressEvent(Id, kind, user, 1, Other, long.MaxValue, "zone",
                kind == ZoneProgressEventKind.ZoneVisited ? Id : "", kind == ZoneProgressEventKind.EnemyKilled ? "enemy" : "");
            byte[]? bytes = null;
            string? error = null;
            try { bytes = ZoneProgressEventCodec.Encode(value); }
            catch (ArgumentException e) { error = e.GetType().Name; }
            rows.Add(new { User = user, Kind = (int)kind, Hex = bytes == null ? null : Convert.ToHexString(bytes), Error = error });
        }
        byte[] saved = ZoneProgressEventCodec.Encode(new ZoneProgressEvent(Id, ZoneProgressEventKind.EnemyKilled,
            "user", 1, Other, 1, "zone", "", "enemy"));
        var invalid = Enumerable.Range(0, saved.Length + 1).Select(length => saved[..length]).ToList();
        invalid.Add(saved.Concat(new byte[] { 0 }).ToArray());
        invalid.Add(new byte[32769]);
        byte[] badUtf8 = (byte[])saved.Clone(); badUtf8[14] = 0xff; invalid.Add(badUtf8);
        byte[] oversized = (byte[])saved.Clone(); BinaryPrimitives.WriteInt32BigEndian(oversized.AsSpan(10), int.MaxValue); invalid.Add(oversized);
        byte[] wrongVersion = (byte[])saved.Clone(); wrongVersion[4] = 0; invalid.Add(wrongVersion);
        byte[] wrongKind = (byte[])saved.Clone(); wrongKind[9] = 3; invalid.Add(wrongKind);
        byte[] zeroGuid = ZoneProgressEventCodec.Encode(new ZoneProgressEvent(Guid.Empty.ToString("D"),
            ZoneProgressEventKind.EnemyKilled, "user", 1, Other, 1, "zone", "", "enemy"));
        invalid.Add(zeroGuid);
        byte[] badEpoch = (byte[])saved.Clone();
        BinaryPrimitives.WriteInt64BigEndian(badEpoch.AsSpan(58), 0);
        invalid.Add(badEpoch);
        return new { Encode = rows, Decode = invalid.Select(bytes => {
            string error = "";
            try { _ = ZoneProgressEventCodec.Decode(bytes); }
            catch (Exception e) when (e is EndOfStreamException or InvalidDataException or ArgumentException) {
                error = e.GetType().Name;
            }
            return new { Hex = bytes.Length > 32768 ? null : Convert.ToHexString(bytes),
                Length = bytes.Length, Valid = ZoneProgressEventSavedBytesCodec.TryDecode(bytes, out _), Error = error };
        }) };
    }

    internal static object Capacity() => new[] { (1, 1), (24, 64), (int.MaxValue, 1), (1, int.MaxValue),
        (32768, 65536), (1, 0), (0, 1), (-1, -1) }.Select(pair => {
        try {
            var capacity = new BoundedEventChannelCapacity(pair.Item1, pair.Item2);
            return new { Placements = pair.Item1, Peers = pair.Item2, Assemblies = capacity.MaximumAssemblies,
                AssemblyBytes = capacity.MaximumAssemblyBytes, ReorderBytes = capacity.MaximumReorderBytes, Error = "" };
        } catch (ArgumentOutOfRangeException e) {
            return new { Placements = pair.Item1, Peers = pair.Item2, Assemblies = 0,
                AssemblyBytes = 0L, ReorderBytes = 0L, Error = e.ParamName ?? "" };
        }
    });

    internal static object Admin() => new[] { "", "a-1", "_a", "光🌿", "path/prefab", "x..y", "x\r", "x\\y",
        "x\0y", new string('a', 80), new string('a', 81), string.Concat(Enumerable.Repeat("🌿", 48)),
        string.Concat(Enumerable.Repeat("🌿", 49)) }.Select(text => new {
        Text = text, Identifier = AdminContractValidation.IsIdentifier(text), CatalogKey = AdminContractValidation.IsCatalogKey(text),
        Request = AdminContractValidation.IsRequestId(text), Payload = AdminContractValidation.IsPayloadJson(text)
    });

    internal static object Bootstrap()
    {
        var output = new List<object>();
        foreach (var zoneName in new[] { "zone", "光🌿", "", new string('x', 128), new string('x', 129) })
        foreach (var encoded in new[] { "AA==", "AB==", "", "AQI=" })
        {
            var hash = new string('a', 64);
            var compact = Id.Replace("-", "");
            var packet = new ZoneLifecycleRecoveryBootstrapHello2Packet {
                BootstrapAttemptId = Id, ProofRevision = 1,
                OriginalAuthorityKey = "lifecycle-recovery-original-v1:" + hash, OriginalAuthoritySha256 = hash,
                ZoneId = compact, ZoneName = zoneName, ZoneGeneration = 1,
                RecoveryLeaseHolderId = compact, RecoveryLeaseRequestId = compact,
                RecoveryLeaseZoneId = compact, RecoveryLeaseRuntimeGeneration = 1,
                RecoveryLeaseUserId = "user", RecoveryLeaseSessionEpoch = 2, RecoveryLeasePlacementId = Other,
                RecoveryLeaseMode = "Recovery", RecoveryLeaseFencingToken = 3, RecoveryLeaseExpiresUnixMilliseconds = long.MaxValue,
                CurrentAuthorityGeneration = 1, CurrentAuthoritySha256 = hash, CurrentAuthorityBase64 = encoded,
                OutboxZoneId = compact, OutboxRuntimeGeneration = 1, OutboxUserId = "user", OutboxSessionEpoch = 2,
                OutboxPlacementId = Other, OutboxSealState = 1, OutboxFinalSequence = -1
            };
            var kind = LifecycleRecoveryWirePacketKind.BootstrapHello;
            var valid = LifecycleRecoveryWireShape.TryValidate(packet, kind, 2);
            var computes = LifecycleRecoveryWireRequestDigest.TryCompute(packet, kind, 2, out string digest);
            output.Add(new { ZoneName = zoneName, Encoded = encoded, Valid = valid, Computes = computes, Digest = digest });
        }
        return output;
    }

    internal static object Orchestration()
    {
        var source = new ZoneTransferAdmissionTuple(2, "session", "user", Id, 1, 2, Id, "gateway", 3,
            Id, Id, "zone", 1, Id, "Initial", "");
        var destination = new ZoneTransferAdmissionTuple(2, "session", "user", Id, 1, 2, Id, "gateway", 3,
            Other, Id, "zone", 2, Other, "Transfer", Other);
        var output = new List<object>();
        byte[] key = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
        foreach (long sequence in new[] { -1L, 0L, 1L, long.MaxValue })
        {
            string digest = new string('a', 64);
            var packet = new ZoneTransferCommit2Packet { FinalEventSequence = sequence, SwitchInputHash = digest };
            ZoneTransferOrchestrationCanonical.Populate(packet, new(Id, Other, digest, source, destination));
            string? mac = null, bytes = null, error = null;
            try {
                bytes = Convert.ToHexString(ZoneTransferOrchestrationCanonical.CanonicalBytes(packet,
                    ZoneTransferOrchestrationCanonical.GatewayToDestination, ZoneTransferOrchestrationCanonical.Commit, sequence, digest));
                mac = packet.Mac = ZoneTransferOrchestrationCanonical.Sign(packet, key);
            }
            catch (InvalidOperationException e) { error = e.GetType().Name; }
            output.Add(new { Sequence = sequence, Hex = bytes, Mac = mac, Error = error,
                Verify = ZoneTransferOrchestrationCanonical.Verify(packet, key) });
        }
        return output;
    }
}
