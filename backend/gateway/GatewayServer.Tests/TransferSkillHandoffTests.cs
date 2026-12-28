using GatewayServer;
using Seamless.ZoneTransfer;
using System.Text;

namespace GatewayServerTests;

public sealed class TransferSkillHandoffTests
{
    private static readonly DateTime Now = new(2026, 9, 12, 12, 0, 0, DateTimeKind.Utc);
    private const string CatalogJson = """{ "skills": [ { "id":"strike", "requiredLevel":1, "cooldownSeconds":5, "effectKind":"PowerStrike", "powerMultiplier":1, "range":1, "halfAngleDeg":1 } ] }""";

    [Fact]
    public void Drain_RejectsNewAdmission_ButConsumesPreexistingResultBeforeFreezing()
    {
        SkillService service = Service(out _);
        var executions = new SkillExecutionCoordinator(service);
        Assert.True(executions.TryStartExecution("session", "user", "strike", 1, Now, out long execution, out _, out _));
        Assert.True(executions.TryBeginTransferDrain("session", Now, out bool complete));
        Assert.False(complete);
        Assert.False(executions.TryStartExecution("session", "user", "strike", 1, Now, out _, out _, out string reject));
        Assert.Equal("TransferDraining", reject);
        Assert.True(executions.TryProcessResult("session", "user", 1, new ExecuteSkillResultPacket { SessionId = "session", SkillId = "strike", ExecutionId = execution, Success = true }, Now.AddMilliseconds(10), out _));
        Assert.True(executions.TryBeginTransferDrain("session", Now.AddMilliseconds(11), out complete));
        Assert.True(complete);
        Assert.Single(service.ExportCooldownsForTransfer("user", Now.AddMilliseconds(11)));
    }

    [Fact]
    public void Drain_UsesExistingThreeSecondTimeoutWithoutInventingAnEarlierTerminalState()
    {
        SkillService service = Service(out _);
        var executions = new SkillExecutionCoordinator(service);
        executions.RegisterPendingForTest("session", "strike", 7, Now);
        Assert.False(executions.TryStartExecution("session", "user", "strike", 1, Now.AddSeconds(3), out _, out _, out string reason));
        Assert.Equal("ExecutionInFlight", reason);
        Assert.True(executions.TryBeginTransferDrain("session", Now.AddSeconds(3), out bool complete));
        Assert.False(complete);
        Assert.True(executions.HasPendingForTest("session"));
        Assert.True(executions.TryBeginTransferDrain("session", Now.AddSeconds(3).AddTicks(1), out complete));
        Assert.True(complete);
        Assert.False(executions.HasPendingForTest("session"));
    }

    [Fact]
    public void DrainFenceWinsWhenItStartsBetweenSkillValidationAndPendingCommit()
    {
        SkillService service = Service(out _);
        var executions = new SkillExecutionCoordinator(service);
        executions.BeforeFinalTransferAdmissionCheckForTest = () =>
        {
            Assert.True(executions.TryBeginTransferDrain("session", Now, out bool complete));
            Assert.True(complete);
        };
        Assert.False(executions.TryStartExecution("session", "user", "strike", 1, Now, out long execution, out _, out string reason));
        Assert.Equal(0, execution);
        Assert.Equal("TransferDraining", reason);
        Assert.False(executions.HasPendingForTest("session"));
    }

    [Fact]
    public void ResultKeepsCorrelationPendingUntilSuccessfulCooldownCommitFinishes()
    {
        SkillService service = Service(out _);
        var executions = new SkillExecutionCoordinator(service);
        Assert.True(executions.TryStartExecution("session", "user", "strike", 1, Now, out long execution, out _, out _));
        executions.BeforeSuccessfulCooldownCommitForTest = () =>
        {
            Assert.True(executions.TryBeginTransferDrain("session", Now.AddMilliseconds(1), out bool complete));
            Assert.False(complete);
        };
        Assert.True(executions.TryProcessResult("session", "user", 1,
            new ExecuteSkillResultPacket { SessionId = "session", SkillId = "strike", ExecutionId = execution, Success = true },
            Now.AddMilliseconds(2), out _));
        Assert.True(executions.TryBeginTransferDrain("session", Now.AddMilliseconds(3), out bool drained));
        Assert.True(drained);
        Assert.Equal(4999, Assert.Single(service.ExportCooldownsForTransfer("user", Now.AddMilliseconds(3))).RemainingMilliseconds);
    }

    [Fact]
    public void FrozenPayload_UsesActualCatalogCooldownStateAndStableSignedBytes()
    {
        SkillService service = Service(out SkillCatalog catalog);
        Assert.Equal(SkillCommandResult.Changed, service.Use("user", "strike", 1, Now));
        var coordinator = new GatewayTransferSkillHandoffCoordinator(new SkillExecutionCoordinator(service), service, catalog, Key());
        ZoneTransferAdmissionTuple source = Tuple("Initial", string.Empty, 1);
        string transfer = Id(80);
        ZoneTransferAdmissionTuple destination = Tuple("Transfer", transfer, 2);
        Assert.True(coordinator.TryDrainAndFreeze(source, destination, transfer, Now.AddMilliseconds(100), out ZoneTransferSkillHandoffPayload? handoff, out string mac, out string reason), reason);
        Assert.NotNull(handoff);
        Assert.True(ZoneTransferHandoffSecret.Verify(handoff!, mac, Key()));
        Assert.Equal("strike", Assert.Single(handoff!.Cooldowns).SkillId);
        Assert.Equal(4900, handoff.Cooldowns[0].RemainingMilliseconds);
        Assert.True(coordinator.TryDrainAndFreeze(source, destination, transfer, Now.AddSeconds(1), out ZoneTransferSkillHandoffPayload? duplicate, out string duplicateMac, out reason), reason);
        Assert.NotSame(handoff, duplicate);
        Assert.Equal(handoff.PayloadHash(), duplicate!.PayloadHash());
        Assert.Equal(mac, duplicateMac);
    }

    [Fact]
    public void InvalidOrConflictingDestinationCannotCreateOrChangeTheSourceDrain()
    {
        SkillService service = Service(out SkillCatalog catalog);
        var executions = new SkillExecutionCoordinator(service);
        var coordinator = new GatewayTransferSkillHandoffCoordinator(executions, service, catalog, Key());
        ZoneTransferAdmissionTuple source = Tuple("Initial", string.Empty, 1);
        string transfer = Id(80);
        ZoneTransferAdmissionTuple destination = Tuple("Transfer", transfer, 2);
        ZoneTransferAdmissionTuple wrongGateway = CopyTuple(destination, gatewayInstanceId: "other-g");

        Assert.False(coordinator.TryDrainAndFreeze(source, wrongGateway, transfer, Now, out _, out _, out string invalidReason));
        Assert.Equal("MismatchedBinding", invalidReason);
        Assert.True(executions.TryStartExecution(source.SessionId, source.UserId, "strike", 1, Now, out long execution, out _, out _));

        Assert.False(coordinator.TryDrainAndFreeze(source, destination, transfer, Now.AddMilliseconds(1), out _, out _, out string drainingReason));
        Assert.Equal("Draining", drainingReason);
        ZoneTransferAdmissionTuple replacement = Tuple("Transfer", transfer, 3);
        Assert.False(coordinator.TryDrainAndFreeze(source, replacement, transfer, Now.AddMilliseconds(2), out _, out _, out string conflictReason));
        Assert.Equal("ConflictingDrain", conflictReason);

        Assert.True(executions.TryProcessResult(source.SessionId, source.UserId, 1,
            new ExecuteSkillResultPacket { SessionId = source.SessionId, SkillId = "strike", ExecutionId = execution, Success = true },
            Now.AddMilliseconds(3), out _));
        Assert.True(coordinator.TryDrainAndFreeze(source, destination, transfer, Now.AddMilliseconds(4), out ZoneTransferSkillHandoffPayload? frozen, out _, out string reason), reason);
        Assert.Equal(destination, frozen!.Destination);
    }

    [Fact]
    public void GatewayHandoffCapacityRetainsItsOwnerUntilExactAbort()
    {
        SkillService service = Service(out SkillCatalog catalog);
        var coordinator = new GatewayTransferSkillHandoffCoordinator(new SkillExecutionCoordinator(service), service, catalog, Key(), maximumOutstanding: 1);
        string firstTransfer = Id(80);
        ZoneTransferAdmissionTuple firstSource = Tuple("Initial", string.Empty, 1);
        ZoneTransferAdmissionTuple firstDestination = Tuple("Transfer", firstTransfer, 2);
        Assert.True(coordinator.TryDrainAndFreeze(firstSource, firstDestination, firstTransfer, Now, out _, out _, out string firstReason), firstReason);

        string secondTransfer = Id(81);
        ZoneTransferAdmissionTuple secondSource = CopyTuple(Tuple("Initial", string.Empty, 3), sessionId: "session-2", userId: "user-2");
        ZoneTransferAdmissionTuple secondDestination = CopyTuple(Tuple("Transfer", secondTransfer, 4), sessionId: "session-2", userId: "user-2");
        Assert.False(coordinator.TryDrainAndFreeze(secondSource, secondDestination, secondTransfer, Now, out _, out _, out string capacityReason));
        Assert.Equal("HandoffCapacity", capacityReason);
        Assert.False(coordinator.TryAbort(Id(99), firstSource));
        Assert.False(coordinator.TryDrainAndFreeze(secondSource, secondDestination, secondTransfer, Now, out _, out _, out capacityReason));
        Assert.Equal("HandoffCapacity", capacityReason);
        Assert.True(coordinator.TryAbort(firstTransfer, firstSource));
        Assert.True(coordinator.TryDrainAndFreeze(secondSource, secondDestination, secondTransfer, Now, out _, out _, out string secondReason), secondReason);
    }

    [Fact]
    public void Payload_DeepCopiesInputsAndExposesNoWritableIdentityOrCooldownCollection()
    {
        ZoneTransferAdmissionTuple source = Tuple("Initial", string.Empty, 1);
        string transfer = Id(80);
        ZoneTransferAdmissionTuple destination = Tuple("Transfer", transfer, 2);
        var supplied = new List<ZoneTransferSkillCooldown> { new("strike", 500) };
        var payload = new ZoneTransferSkillHandoffPayload(Id(81), transfer, source, destination, supplied);
        string before = payload.PayloadHash();
        supplied[0] = new ZoneTransferSkillCooldown("strike", 1);
        supplied.Add(new ZoneTransferSkillCooldown("unknown", 1));
        Assert.Equal(before, payload.PayloadHash());
        Assert.Equal(500, Assert.Single(payload.Cooldowns).RemainingMilliseconds);
        Assert.All(typeof(ZoneTransferAdmissionTuple).GetProperties(), property => Assert.False(property.CanWrite));
        Assert.All(typeof(ZoneTransferSkillHandoffPayload).GetProperties(), property => Assert.False(property.CanWrite));
        Assert.Throws<NotSupportedException>(() => ((IList<ZoneTransferSkillCooldown>)payload.Cooldowns)[0] = new ZoneTransferSkillCooldown("strike", 2));
    }

    [Fact]
    public void SharedPayload_RejectsTamperingAndSecretReuseWithoutExposingSecrets()
    {
        ZoneTransferSkillHandoffPayload payload = Payload();
        Assert.True(ZoneTransferHandoffSecret.TryDecode(Convert.ToBase64String(Key()), out _));
        Assert.False(ZoneTransferHandoffSecret.IsValidForRemoteV2(Convert.ToBase64String(Key()), new[] { Convert.ToBase64String(Key()) }));
        Assert.False(ZoneTransferHandoffSecret.IsValidForRemoteV2("MDEyMzQ1Njc4OTAxMjM0NTY3ODkwMTIzNDU2Nzg5MDE=", Array.Empty<string>()));
        string mac = ZoneTransferHandoffSecret.Sign(payload, Key());
        Assert.True(ZoneTransferHandoffSecret.Verify(payload, mac, Key()));
        var changed = new ZoneTransferSkillHandoffPayload(payload.HandoffId, payload.TransferId, payload.Source, payload.Destination, new[] { new ZoneTransferSkillCooldown("strike", 2) });
        Assert.False(ZoneTransferHandoffSecret.Verify(changed, mac, Key()));
    }

    [Fact]
    public void CatalogAuthorityRejectsUnknownOversizedAndPerSkillOverlongCooldowns()
    {
        var supplied = new[] { new TransferSkillCatalogEntry("strike", 5000) };
        var catalog = new TransferSkillCatalogSnapshot(supplied, maximumSkillIdUtf8Bytes: 6);
        supplied[0] = new TransferSkillCatalogEntry("other", 1);
        ZoneTransferSkillHandoffPayload payload = Payload();
        Assert.True(payload.IsValid(catalog, out _));
        Assert.Equal("strike", Assert.Single(catalog.Entries).SkillId);
        Assert.Throws<NotSupportedException>(() => ((IList<TransferSkillCatalogEntry>)catalog.Entries)[0] = new TransferSkillCatalogEntry("other", 1));
        Assert.False(WithCooldowns(payload, new ZoneTransferSkillCooldown("unknown", 1)).IsValid(catalog, out _));
        Assert.False(WithCooldowns(payload, new ZoneTransferSkillCooldown("strike-long-id", 1)).IsValid(catalog, out _));
        Assert.False(WithCooldowns(payload, new ZoneTransferSkillCooldown("strike", 5001)).IsValid(catalog, out _));
        Assert.False(WithCooldowns(payload, new ZoneTransferSkillCooldown("strike", 1), new ZoneTransferSkillCooldown("unknown", 1)).IsValid(catalog, out _));
    }

    [Fact]
    public void ImportLedger_IsBoundedExactAndKeepsFirstImportTimeAndFrozenPayload()
    {
        ZoneTransferSkillHandoffPayload payload = Payload();
        ZoneTransferAdmissionTuple destination = payload.Destination;
        var ledger = new ZoneTransferSkillHandoffImportLedger(1, TransferCatalog());
        string hash = payload.PayloadHash();
        Assert.True(ledger.TryImport(payload, hash, "gateway", destination, 100, out string ack));
        Assert.True(ledger.TryImport(payload.Copy(), hash, "gateway", destination.Copy(), 999, out string duplicateAck));
        Assert.Equal(ack, duplicateAck);
        Assert.False(ledger.TryGetForActivation(payload.HandoffId, hash, destination, 99, out _, out _));
        Assert.True(ledger.TryGetForActivation(payload.HandoffId, hash, destination, 100, out IReadOnlyList<ZoneTransferSkillCooldown> cooldowns, out long importedAt));
        Assert.Equal(100, importedAt);
        Assert.Equal(500, Assert.Single(cooldowns).RemainingMilliseconds);
        ZoneTransferSkillHandoffPayload conflict = new(payload.HandoffId, Id(82), payload.Source, Tuple("Transfer", Id(82), 2), payload.Cooldowns);
        Assert.False(ledger.TryImport(conflict, conflict.PayloadHash(), "gateway", conflict.Destination, 101, out _));
        Assert.False(ledger.TryAbort(payload.HandoffId, "wrong", destination));
        Assert.True(ledger.TryAbort(payload.HandoffId, hash, destination));
        Assert.Equal(0, ledger.Count);
    }

    [Fact]
    public void ExactAbortRemovesOnlyItsOwnRetainedImport()
    {
        ZoneTransferSkillHandoffPayload first = Payload();
        ZoneTransferSkillHandoffPayload second = new(Id(84), first.TransferId, first.Source, first.Destination, first.Cooldowns);
        var ledger = new ZoneTransferSkillHandoffImportLedger(2, TransferCatalog());
        string firstHash = first.PayloadHash();
        string secondHash = second.PayloadHash();
        Assert.True(ledger.TryImport(first, firstHash, "gateway", first.Destination, 100, out _));
        Assert.True(ledger.TryImport(second, secondHash, "gateway", second.Destination, 200, out _));
        Assert.True(ledger.TryAbort(first.HandoffId, firstHash, first.Destination));
        Assert.Equal(1, ledger.Count);
        Assert.False(ledger.TryGetForActivation(first.HandoffId, firstHash, first.Destination, 200, out _, out _));
        Assert.True(ledger.TryGetForActivation(second.HandoffId, secondHash, second.Destination, 200, out _, out long importedAt));
        Assert.Equal(200, importedAt);
    }

    [Fact]
    public void SharedDecodeRejectsOversizedInputBeforeBase64Decode()
    {
        Assert.False(ZoneTransferSkillHandoffPayload.TryDecodeBase64(new string('A', ZoneTransferSkillHandoffPayload.MaximumEncodedLength + 1), out _));
        ZoneTransferSkillHandoffPayload payload = Payload();
        Assert.True(ZoneTransferSkillHandoffPayload.TryDecodeBase64(payload.EncodeBase64(), out ZoneTransferSkillHandoffPayload? decoded));
        Assert.Equal(payload.PayloadHash(), decoded!.PayloadHash());
    }

    [Fact]
    public void SharedDecodeRejectsInvalidUtf8AndTrailingNonCanonicalBytes()
    {
        byte[] malformedUtf8 = Payload().CanonicalBytes();
        byte[] skillId = Encoding.UTF8.GetBytes("strike");
        int skillOffset = Find(malformedUtf8, skillId);
        Assert.True(skillOffset >= 0);
        malformedUtf8[skillOffset] = 0xff;
        Assert.False(ZoneTransferSkillHandoffPayload.TryDecodeBase64(Convert.ToBase64String(malformedUtf8), out _));

        byte[] canonical = Payload().CanonicalBytes();
        Array.Resize(ref canonical, canonical.Length + 1);
        Assert.False(ZoneTransferSkillHandoffPayload.TryDecodeBase64(Convert.ToBase64String(canonical), out _));
    }

    [Fact]
    public void GatewayFreezeRejectsCatalogValidPayloadThatExceedsWireBound()
    {
        string[] ids = Enumerable.Range(0, 100).Select(index => $"skill-{index:D3}-" + new string((char)('a' + index % 26), 110)).ToArray();
        string json = "{\"skills\":[" + string.Join(",", ids.Select(id => $"{{\"id\":\"{id}\",\"requiredLevel\":1,\"cooldownSeconds\":5,\"effectKind\":\"PowerStrike\",\"powerMultiplier\":1,\"range\":1,\"halfAngleDeg\":1}}")) + "]}";
        Assert.True(SkillCatalog.TryParse(json, out SkillCatalog catalog, out string error), error);
        var service = new SkillService(catalog);
        foreach (string id in ids) Assert.Equal(SkillCommandResult.Changed, service.Use("user", id, 1, Now));
        var coordinator = new GatewayTransferSkillHandoffCoordinator(new SkillExecutionCoordinator(service), service, catalog, Key());
        string transfer = Id(83);
        Assert.False(coordinator.TryDrainAndFreeze(Tuple("Initial", string.Empty, 1), Tuple("Transfer", transfer, 2), transfer,
            Now.AddMilliseconds(1), out ZoneTransferSkillHandoffPayload? payload, out _, out string reason));
        Assert.Null(payload);
        Assert.Equal("PayloadTooLarge", reason);
    }

    [Fact]
    public void UdpControlPacket_RequiresCanonicalHashAndMacBeforeItReachesTheImporter()
    {
        ZoneTransferSkillHandoffPayload payload = Payload();
        var packet = new ZoneTransferSkillHandoff2Packet { PayloadBase64 = payload.EncodeBase64(), PayloadHash = payload.PayloadHash(), Mac = ZoneTransferHandoffSecret.Sign(payload, Key()) };
        Assert.True(ZoneTransferSkillHandoffPacketValidation.IsValid(packet));
        packet.Mac = packet.Mac.ToUpperInvariant();
        Assert.False(ZoneTransferSkillHandoffPacketValidation.IsValid(packet));
        packet.Mac = ZoneTransferHandoffSecret.Sign(payload, Key()); packet.PayloadHash = new string('0', 64);
        Assert.True(ZoneTransferSkillHandoffPacketValidation.IsValid(packet));
        Assert.NotEqual(payload.PayloadHash(), packet.PayloadHash);
    }

    private static SkillService Service(out SkillCatalog catalog)
    {
        Assert.True(SkillCatalog.TryParse(CatalogJson, out catalog, out string error), error);
        return new SkillService(catalog);
    }

    private static TransferSkillCatalogSnapshot TransferCatalog() => new(new[] { new TransferSkillCatalogEntry("strike", 5000) }, maximumSkillIdUtf8Bytes: 6);
    private static byte[] Key() => Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();

    private static ZoneTransferSkillHandoffPayload Payload()
    {
        string transfer = Id(70);
        return new ZoneTransferSkillHandoffPayload(Id(71), transfer, Tuple("Initial", string.Empty, 1), Tuple("Transfer", transfer, 2), new[] { new ZoneTransferSkillCooldown("strike", 500) });
    }

    private static ZoneTransferSkillHandoffPayload WithCooldowns(ZoneTransferSkillHandoffPayload payload, params ZoneTransferSkillCooldown[] cooldowns)
        => new(payload.HandoffId, payload.TransferId, payload.Source, payload.Destination, cooldowns);

    private static ZoneTransferAdmissionTuple Tuple(string purpose, string transfer, int serial) => new(
        2, "session", "user", Id(1), 1, 1, Id(2), "gateway", 1, Id(10 + serial), Id(20 + serial), "zone", serial,
        Id(30 + serial), purpose, transfer);

    private static ZoneTransferAdmissionTuple CopyTuple(ZoneTransferAdmissionTuple value, string? gatewayInstanceId = null,
        string? sessionId = null, string? userId = null) => new(
        value.ProtocolVersion, sessionId ?? value.SessionId, userId ?? value.UserId, value.AuthSessionId, value.SessionEpoch,
        value.ConsumerEpoch, value.ConsumerClaimId, gatewayInstanceId ?? value.GatewayInstanceId, value.RoutingOwnerFencingToken,
        value.PlacementId, value.ZoneId, value.ZoneName, value.ZoneGeneration, value.AdmissionAttemptId, value.AdmissionPurpose, value.TransferId);

    private static string Id(int value) => new Guid(value, 0, 0, new byte[8]).ToString("D");

    private static int Find(byte[] haystack, byte[] needle)
    {
        for (int offset = 0; offset <= haystack.Length - needle.Length; offset++)
        {
            bool equal = true;
            for (int index = 0; index < needle.Length; index++) if (haystack[offset + index] != needle[index]) { equal = false; break; }
            if (equal) return offset;
        }
        return -1;
    }
}
