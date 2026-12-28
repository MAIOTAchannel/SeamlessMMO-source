using Seamless.ZoneTransfer;
using static Seamless.ZoneTransfer.ZoneTransferOrchestrationCanonical;

static class TransferVectors
{
    private const string Id = AdditionalVectors.Id;
    private const string Other = AdditionalVectors.Other;
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
    private static readonly ZoneTransferAdmissionTuple Source = new(2, "session", "user", Id, 1, 2, Id, "gateway", 3,
        Id, Id, "zone", 1, Id, "Initial", "");
    private static readonly ZoneTransferAdmissionTuple Destination = new(2, "session", "user", Id, 1, 2, Id, "gateway", 3,
        Other, Id, "zone", 2, Other, "Transfer", Other);

    internal static object HandoffDecode()
    {
        var payload = new ZoneTransferSkillHandoffPayload(Id, Other, Source, Destination,
            new[] { new ZoneTransferSkillCooldown("🌿", 123) });
        byte[] bytes = payload.CanonicalBytes();
        var cases = new List<string> { "", "AB==", "AA==", "AQI=", payload.EncodeBase64(), payload.EncodeBase64() + " " };
        foreach (int size in new[] { 1, 2, 3, 4, 35, bytes.Length - 1 }) cases.Add(Convert.ToBase64String(bytes[..size]));
        cases.Add(Convert.ToBase64String(bytes.Concat(new byte[] { 0 }).ToArray()));
        byte[] invalidUtf8 = (byte[])bytes.Clone(); invalidUtf8[^12] = 0xff;
        cases.Add(Convert.ToBase64String(invalidUtf8));
        byte[] badLength = (byte[])bytes.Clone(); badLength[0] = 0x7f;
        cases.Add(Convert.ToBase64String(badLength));
        var rows = cases.Select(encoded => new { Encoded = encoded, Length = encoded.Length,
            Valid = ZoneTransferSkillHandoffPayload.TryDecodeBase64(encoded, out _) }).ToList();
        int oversized = ZoneTransferSkillHandoffPayload.MaximumEncodedLength + 4;
        rows.Add(new { Encoded = (string?)null, Length = oversized,
            Valid = ZoneTransferSkillHandoffPayload.TryDecodeBase64(new string('A', oversized), out _) });
        return rows;
    }

    internal static object HandoffCatalog()
    {
        var catalog = new TransferSkillCatalogSnapshot(new[] { new TransferSkillCatalogEntry("a", 500),
            new TransferSkillCatalogEntry("🌿", 3600000), new TransferSkillCatalogEntry("\ue000", 42) });
        var rows = new[] {
            Array.Empty<ZoneTransferSkillCooldown>(), new[] { new ZoneTransferSkillCooldown("a", 501) },
            new[] { new ZoneTransferSkillCooldown("a", 500) }, new[] { new ZoneTransferSkillCooldown("a", -1) },
            new[] { new ZoneTransferSkillCooldown("b", 0) }, new[] { new ZoneTransferSkillCooldown("🌿", 3600000) },
            new[] { new ZoneTransferSkillCooldown("🌿", 5), new ZoneTransferSkillCooldown("\ue000", 5) },
            new[] { new ZoneTransferSkillCooldown("\ue000", 5), new ZoneTransferSkillCooldown("🌿", 5) },
            new[] { new ZoneTransferSkillCooldown("a", 0), new ZoneTransferSkillCooldown("a", 0) },
            Enumerable.Range(0, 257).Select(i => new ZoneTransferSkillCooldown(i.ToString("D3"), 0)).ToArray()
        };
        return rows.Select(cooldowns => {
            var value = new ZoneTransferSkillHandoffPayload(Id, Other, Source, Destination, cooldowns);
            _ = value.IsValid(out string reason);
            _ = value.IsValid(catalog, out string catalogReason);
            return new { Cooldowns = cooldowns, Reason = reason, CatalogReason = catalogReason };
        });
    }

    internal static object Orchestration()
    {
        var handoff = new ZoneTransferSkillHandoffPayload(Id, Other, Source, Destination, Array.Empty<ZoneTransferSkillCooldown>());
        string hash = handoff.PayloadHash();
        string base64 = handoff.EncodeBase64();
        string handoffMac = ZoneTransferHandoffSecret.Sign(handoff, Key);
        var identity = new ZoneTransferOrchestrationIdentity(Id, Other, hash, Source, Destination);
        var rows = new List<object>();
        void Add(ZoneTransferOrchestrationPacket packet, string direction, string kind, Func<string> sign, Func<bool> verify,
            long? final = null, string? switchHash = null, string? receipt = null, string? outcome = null,
            string? retirement = null, string? retired = null, string? applied = null, string? payload = null, string? payloadMac = null)
        {
            Populate(packet, identity);
            string bytes = Convert.ToHexString(CanonicalBytes(packet, direction, kind,
                final, switchHash, receipt, outcome, retirement, retired, applied, payload, payloadMac));
            packet.Mac = sign();
            bool valid = verify();
            string mac = packet.Mac;
            packet.Mac = new string('0', 64);
            rows.Add(new { Kind = kind, Hash = hash, Final = final, SwitchHash = switchHash, Receipt = receipt,
                Outcome = outcome, Retirement = retirement, Retired = retired, Applied = applied,
                Payload = payload, PayloadMac = payloadMac, Hex = bytes, Mac = mac, Valid = valid, Tampered = verify() });
        }
        var begin = new ZoneTransferDrainBegin2Packet { RetirementId = Id, HandoffPayloadBase64 = base64, HandoffMac = handoffMac };
        Add(begin, GatewayToSource, DrainBegin, () => Sign(begin, Key), () => Verify(begin, Key),
            retirement: Id, payload: base64, payloadMac: handoffMac);
        var ready = new ZoneTransferDrainReady2Packet { FinalEventSequence = 13, HasMotionState = true, SpawnX = 3 };
        Add(ready, SourceToGateway, DrainReady, () => Sign(ready, Key), () => Verify(ready, Key), final: 13);
        var abort = new ZoneTransferDrainAbort2Packet();
        Add(abort, GatewayToSource, DrainAbort, () => Sign(abort, Key), () => Verify(abort, Key));
        var ack = new ZoneTransferDrainAbortAck2Packet { AbortReceiptId = Id, Outcome = "Aborted" };
        Add(ack, SourceToGateway, DrainAbortAck, () => Sign(ack, Key), () => Verify(ack, Key), receipt: Id, outcome: "Aborted");
        var commit = new ZoneTransferCommit2Packet { FinalEventSequence = 13, SwitchInputHash = hash, HasInputState = true, InputX = -5 };
        Add(commit, GatewayToDestination, Commit, () => Sign(commit, Key), () => Verify(commit, Key), final: 13, switchHash: hash);
        var activated = new ZoneTransferActivated2Packet { FinalEventSequence = 13, SwitchInputHash = hash, ActivationReceiptId = Id };
        Add(activated, DestinationToGateway, Activated, () => Sign(activated, Key), () => Verify(activated, Key), final: 13, switchHash: hash, receipt: Id);
        var applied = new ZoneTransferRetirementApplied2Packet { FinalEventSequence = 13, RetirementId = Id, SourceRetireReceiptId = Other, AppliedId = Id };
        Add(applied, SourceToGateway, RetirementApplied, () => Sign(applied, Key), () => Verify(applied, Key), final: 13, retirement: Id, retired: Other, applied: Id);
        var receipt = new ZoneTransferRetirementAppliedReceipt2Packet { FinalEventSequence = 13, RetirementId = Id, SourceRetireReceiptId = Other, AppliedId = Id };
        Add(receipt, GatewayToSource, RetirementAppliedReceipt, () => Sign(receipt, Key), () => Verify(receipt, Key), final: 13, retirement: Id, retired: Other, applied: Id);
        return rows;
    }
}
