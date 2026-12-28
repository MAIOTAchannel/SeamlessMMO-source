using System.Reflection;
using LiteNetLib.Utils;

static class GatewayControlVectors
{
    private const string Id = AdditionalVectors.Id;
    private const string CompactId = "abcdef010102030405061234567890ab";
    private const long MaxExpiry = 253_402_300_799_999L;
    private const long Now = 1_893_456_000_000L;

    internal static object Cases()
    {
        Type[] types = {
            typeof(ZoneAdmissionCommitted2Packet),
            typeof(ZoneAdmissionCommittedReceipt2Packet),
            typeof(ZoneProgressEventRequest2Packet),
            typeof(ZoneProgressEventTerminal2Packet),
            typeof(ZoneNormalCloseBegin2Packet),
            typeof(ZoneNormalCloseReady2Packet),
            typeof(ZoneSourceRetire2Packet),
            typeof(ZoneSourceRetireReceipt2Packet),
            typeof(ZoneSourceRetireConfirm2Packet),
            typeof(ZoneNormalRetirementApplied2Packet),
            typeof(ZoneNormalRetirementAppliedReceipt2Packet),
            typeof(ZoneTransferSkillHandoff2Packet),
            typeof(ZoneTransferSkillHandoffAck2Packet),
            typeof(ZoneGatherPermitRequest2Packet),
            typeof(ZoneGatherPermitGrant2Packet),
            typeof(ZoneGatherPermitRelease2Packet),
            typeof(ZoneGatherPermitReleaseReceipt2Packet),
            typeof(ZoneGatherPermitRecoveryOffer2),
            typeof(ZoneGatherPermitRecoveryClaim2),
        };
        Type[] validators = { typeof(ZoneEventTransportPacketValidation), typeof(ZoneNormalClosePacketValidation),
            typeof(ZoneSourceRetirePacketValidation), typeof(ZoneTransferSkillHandoffPacketValidation),
            typeof(ZoneGatherPermitPacketValidation), typeof(ZoneGatherPermitRecoveryPacketValidation) };
        var shared = new Dictionary<string, object> {
            ["ProtocolVersion"] = 2, ["SessionId"] = "session", ["UserId"] = "user",
            ["AuthSessionId"] = Id, ["SessionEpoch"] = 1L, ["ConsumerEpoch"] = 2L, ["ConsumerClaimId"] = Id,
            ["GatewayInstanceId"] = "gateway", ["RoutingOwnerFencingToken"] = 1L, ["PlacementId"] = Id,
            ["ZoneId"] = CompactId, ["ZoneName"] = "zone", ["ZoneGeneration"] = 1L,
            ["AdmissionAttemptId"] = Id, ["AdmissionPurpose"] = "Initial", ["TransferId"] = "",
            ["RetirementId"] = Id, ["RetirementReason"] = "Close", ["FinalEventSequence"] = 0L,
            ["ReceiptId"] = Id, ["SourceRetireReceiptId"] = Id, ["AppliedId"] = Id,
            ["AttemptId"] = Id, ["HolderId"] = CompactId, ["RequestId"] = CompactId, ["RuntimeGeneration"] = 1L,
            ["Mode"] = "Active", ["FencingToken"] = 1L, ["ExpiresUnixMilliseconds"] = MaxExpiry, ["SavedBytes"] = 1,
            ["EventId"] = Id, ["EventSequence"] = 1L, ["EventKind"] = "EnemyKilled", ["SavedBytesSha256"] = new string('a', 64),
            ["Recorded"] = true, ["Outcome"] = "Ok", ["HandoffId"] = Id, ["PayloadBase64"] = "not base64",
            ["PayloadHash"] = new string('a', 64), ["Mac"] = new string('a', 64), ["Acknowledgement"] = " ",
            ["NodeId"] = "", ["TransferGeneration"] = 0, ["PermitId"] = Id, ["CommandEpoch"] = 1L, ["Sequence"] = 1L,
            ["Operation"] = "Gather", ["CommandInputHash"] = new string('A', 64), ["FrozenRequestByteCount"] = 1,
            ["LeaseHolderId"] = CompactId, ["LeaseRequestId"] = CompactId, ["LeaseMode"] = "Active",
            ["LeaseRuntimeGeneration"] = 1L, ["LeaseFencingToken"] = 1L, ["LeaseExpiresUnixMilliseconds"] = MaxExpiry,
            ["CurrentConsumerEpoch"] = 3L, ["CurrentConsumerClaimId"] = Id, ["CurrentGatewayInstanceId"] = "gw",
            ["CurrentRoutingOwnerFencingToken"] = 1L
        };
        var mutations = new Dictionary<string, object[]> {
            ["ProtocolVersion"] = new object[]{ 0, 1, 3 },
            ["SessionId"] = new object[]{ "", "\u2003", new string('é', 64), new string('é', 65) },
            ["UserId"] = new object[]{ " ", new string('u', 128), new string('u', 129) },
            ["ZoneId"] = new object[]{ Id, CompactId.ToUpperInvariant(), "zone-text", "" },
            ["ZoneName"] = new object[]{ "🌿", " ", new string('x', 129) },
            ["AdmissionPurpose"] = new object[]{ "", "Transfer", "initial" },
            ["RetirementReason"] = new object[]{ "", "Switch", "close" },
            ["FinalEventSequence"] = new object[]{ -1L, long.MaxValue },
            ["HolderId"] = new object[]{ Id, CompactId.ToUpperInvariant(), new string('0', 32) },
            ["RequestId"] = new object[]{ Id, CompactId.ToUpperInvariant() },
            ["Mode"] = new object[]{ "Recovery", "active", "" },
            ["SavedBytes"] = new object[]{ 0, 32768, 32769 },
            ["Recorded"] = new object[]{ false },
            ["EventKind"] = new object[]{ "ZoneVisited", "Gather", "" },
            ["Outcome"] = new object[]{ "UnknownEnemy", "NoChange", "LimitReached", "PlacementNotRegistered", "PlacementMismatch",
                "PlacementInactive", "Invalid", "ok" },
            ["PayloadBase64"] = new object[]{ "", new string('x', 16384), new string('x', 16385),
                string.Concat(Enumerable.Repeat("🌿", 8192)), string.Concat(Enumerable.Repeat("🌿", 8193)) },
            ["Acknowledgement"] = new object[]{ "", new string('x', 20480), new string('x', 20481) },
            ["NodeId"] = new object[]{ " ", new string('é', 64), new string('é', 65) },
            ["TransferGeneration"] = new object[]{ -1, int.MaxValue },
            ["Sequence"] = new object[]{ 0L, long.MaxValue - 1, long.MaxValue },
            ["Operation"] = new object[]{ "", "gather" },
            ["FrozenRequestByteCount"] = new object[]{ 0, 32768, 32769 },
            ["LeaseMode"] = new object[]{ "", "Recovery" },
            ["LeaseRuntimeGeneration"] = new object[]{ 0L, 2L },
            ["LeaseExpiresUnixMilliseconds"] = new object[]{ 0L, MaxExpiry - 1, MaxExpiry + 1 },
            ["CurrentConsumerEpoch"] = new object[]{ 1L, 2L, long.MaxValue },
            ["CurrentGatewayInstanceId"] = new object[]{ "", new string('a', 128), new string('a', 129),
                string.Concat(Enumerable.Repeat("🌿", 64)), string.Concat(Enumerable.Repeat("🌿", 65)) }
        };
        foreach (string field in new[] { "AttemptId", "AuthSessionId", "ConsumerClaimId", "PlacementId", "AdmissionAttemptId",
            "RetirementId", "ReceiptId", "SourceRetireReceiptId", "AppliedId", "EventId", "HandoffId", "PermitId", "CurrentConsumerClaimId" })
            mutations[field] = new object[]{ "", CompactId, "00000000-0000-0000-0000-000000000000" };
        foreach (string field in new[] { "SessionEpoch", "ConsumerEpoch", "RoutingOwnerFencingToken", "ZoneGeneration",
            "RuntimeGeneration", "FencingToken", "ExpiresUnixMilliseconds", "EventSequence", "CommandEpoch",
            "LeaseFencingToken", "CurrentRoutingOwnerFencingToken" })
            mutations[field] = new object[]{ 0L };
        foreach (string field in new[] { "SavedBytesSha256", "PayloadHash", "Mac", "CommandInputHash" })
            mutations[field] = new object[]{ "", new string('g', 64),
                new string(field == "CommandInputHash" ? 'a' : 'A', 64) };
        mutations["LeaseHolderId"] = mutations["LeaseRequestId"] = new object[]{ "", Id };

        var groups = new List<object>();
        foreach (Type type in types) {
            var method = validators.Select(t => t.GetMethod("IsValid", new[] { type })).Single(m => m?.GetParameters()[0].ParameterType == type)!;
            var defaults = shared.Where(x => type.GetProperty(x.Key) != null).ToDictionary(x => x.Key, x => x.Value);
            if (type == typeof(ZoneTransferSkillHandoffAck2Packet)) defaults["TransferId"] = Id;
            var rows = new List<object>();
            void Add(string name, Dictionary<string, object> change)
            {
                object packet = Activator.CreateInstance(type)!;
                foreach (var (key, value) in defaults.Concat(change)) {
                    var prop = type.GetProperty(key)!;
                    prop.SetValue(packet, key == "SavedBytes" ? new byte[(int)value] : value);
                }
                bool valid = (bool)method.Invoke(null, new[] { packet })!;
                bool? ack = packet is ZoneProgressEventTerminal2Packet terminal ? ZoneEventTransportPacketValidation.IsAcknowledgable(terminal) : null;
                int? serialized = null;
                if (valid && packet is ZoneProgressEventRequest2Packet request) {
                    var writer = new NetDataWriter();
                    new NetPacketProcessor().Write(writer, request);
                    serialized = writer.Length;
                }
                rows.Add(new { Name = name, Change = change, Valid = valid, Ack = ack, Serialized = serialized });
            }
            Add("baseline", new());
            foreach (var (field, values) in mutations) {
                if (!defaults.ContainsKey(field)) continue;
                for (int index = 0; index < values.Length; index++) Add(field + "/" + index, new() { [field] = values[index] });
            }
            if (defaults.ContainsKey("AdmissionPurpose")) {
                Add("transfer-valid", new() { ["AdmissionPurpose"] = "Transfer", ["TransferId"] = Id });
                Add("transfer-invalid", new() { ["AdmissionPurpose"] = "Transfer", ["TransferId"] = CompactId });
                Add("initial-with-transfer", new() { ["TransferId"] = Id });
            }
            if (type == typeof(ZoneProgressEventTerminal2Packet)) {
                foreach (string outcome in new[]{ "NoChange", "UnknownEnemy", "Ok", "LimitReached", "PlacementInactive" })
                    Add("zone-visited-" + outcome, new() { ["EventKind"] = "ZoneVisited", ["Outcome"] = outcome });
            }
            if (type == typeof(ZoneProgressEventRequest2Packet))
                Add("maximum-shaped-request", new() { ["SavedBytes"] = 32768, ["ZoneId"] = new string('z', 128),
                    ["UserId"] = new string('u', 128), ["Mode"] = "Recovery" });
            groups.Add(new { Type = type.Name, Defaults = defaults, Rows = rows });
        }
        var eventBounds = new { ZoneEventTransportPacketValidation.ProtocolVersion, ZoneEventTransportPacketValidation.MinSavedBytes,
            ZoneEventTransportPacketValidation.MaxSavedBytes, ZoneEventTransportPacketValidation.MaxSerializedRequestBytes,
            ZoneGatherPermitPacketValidation.MinFrozenRequestByteCount, ZoneGatherPermitPacketValidation.MaxFrozenRequestByteCount };
        return new { Now, Groups = groups, Bounds = eventBounds,
            NullReceipt = ZoneSourceRetirePacketValidation.IsValid(new ZoneSourceRetireReceipt2Packet {
                ProtocolVersion = 2, SessionId = "session", UserId = "user", AuthSessionId = Id, SessionEpoch = 1,
                ConsumerEpoch = 2, ConsumerClaimId = Id, GatewayInstanceId = "gateway", RoutingOwnerFencingToken = 1, PlacementId = Id,
                ZoneId = CompactId, ZoneName = "zone", ZoneGeneration = 1, AdmissionAttemptId = Id, AdmissionPurpose = "Initial",
                RetirementId = Id, RetirementReason = "Close", FinalEventSequence = 0, ReceiptId = null!
            }) };
    }
}
