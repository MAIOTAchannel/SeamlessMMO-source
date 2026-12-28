using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NUnit.Framework;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;

public sealed class ZoneLifecycleAuthoritySidecarTests
{
    private string _directory;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "zone-lifecycle-authority-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Test]
    public void MaximumShapeExactlyFitsDerivedCodecAndAllByteInputsAreCopied()
    {
        ZoneTransferSkillHandoffPayload payload = MaximumHandoff();
        Assert.That(payload.CanonicalBytes().Length, Is.EqualTo(ZoneLifecycleHandoffCanonical.MaximumEncodedBytes));
        byte[] input = payload.CanonicalBytes(); byte[] original = input.ToArray();
        var handoff = new ZoneLifecycleSignedHandoff(input, new string('b', 64)); input[0] ^= 0xff;
        Assert.That(handoff.CanonicalBytes, Is.EqualTo(original));

        ZoneLifecycleFullC2 c2 = ZoneLifecycleAuthorityAdapters.FromTuple(payload.Source);
        var permit = new ZoneLifecycleGatherPermit(c2, Id(30), long.MaxValue, long.MaxValue - 1, "Gather", new string('A', 64), ZoneLifecycleGatherPermit.MaximumFrozenRequestByteCount);
        var identity = c2.PlacementIdentity();
        var correlations = new ZoneLifecycleCorrelations(Id(31), Id(32), handoff.TransferId, handoff.HandoffId, handoff.PayloadHash);
        var receipt = new ZoneLifecycleRetirementReceipt(correlations.RetirementId, "Switch", long.MaxValue, Id(33));
        var record = new ZoneLifecycleAuthorityRecord(long.MaxValue, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.ReceiptReady,
            ZoneLifecyclePermitPhase.Released, ZoneLifecycleOperationIntent.Switch, ZoneLifecycleRecoveryAction.None,
            c2, new ZoneLifecycleOriginalLease(identity, ZoneLifecycleLeaseMode.Recovery, long.MaxValue),
            new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Sealed, long.MaxValue, long.MaxValue, long.MaxValue),
            correlations, receipt, permit, handoff);
        byte[] encoded = ZoneLifecycleAuthorityCodec.Encode(record);

        Assert.That(encoded.Length, Is.EqualTo(ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes));
        Assert.That(ZoneLifecycleAuthoritySidecar.SlotBytes, Is.EqualTo(64 + encoded.Length + 132));
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(encoded, out ZoneLifecycleAuthorityRecord decoded), Is.True);
        Assert.That(decoded.OriginalC2, Is.EqualTo(c2));
        Assert.That(decoded.Handoff.CanonicalBytes, Is.EqualTo(original));
        byte[] withSuffix = encoded.Concat(new byte[] { 0 }).ToArray();
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(withSuffix, out _), Is.False, "strict codec rejects trailing data");
    }

    [Test]
    public void EncodeDecodeRoundTripsAnNFormatZoneManagerZoneIdExactlyWithNoNormalization()
    {
        // ZoneManager issues zone ids as Guid.NewGuid().ToString("N"). Before this fix, ZoneLifecycleFullC2's zone id
        // field used the same D-only Guid() validator as every other guid field, so Encode() threw ArgumentException
        // for any zone registered under an "N" id the moment a lifecycle checkpoint needed to be persisted.
        //
        // ZoneId is encoded via Text (an opaque canonical string), not Guid (16 raw bytes with no format tag), so it
        // must come back byte-for-byte identical to what was written — never silently rewritten to "D". A record
        // reloaded from disk after a restart still has to match a live "N" registration by plain string equality
        // (ZoneLifecycleRecoveryDiscovery's `c2.ZoneId != zoneId` lineage check), so any normalization here would
        // reopen the exact admission-closed bug this whole fix addresses, just on the persisted-recovery path
        // instead of the live-admission path.
        string nZoneId = Guid.NewGuid().ToString("N");
        var c2 = new ZoneLifecycleFullC2(2, "session", "user", Id(2), 3, 4, Id(3), "gateway", 5,
            Id(101), nZoneId, "zone", 6, Id(301), "Initial", string.Empty);
        var identity = c2.PlacementIdentity();
        var record = Initial(c2, new FakeLease(identity, ZoneLifecycleLeaseMode.Active, 7));

        byte[] encoded = ZoneLifecycleAuthorityCodec.Encode(record);
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(encoded, out ZoneLifecycleAuthorityRecord decoded), Is.True);
        Assert.That(decoded.OriginalC2.ZoneId, Is.EqualTo(nZoneId), "zone id must round-trip in its original N format, not be rewritten to D");
        Assert.That(decoded.OriginalLease.Identity.ZoneId, Is.EqualTo(nZoneId));
        Assert.That(decoded.Outbox.Identity.ZoneId, Is.EqualTo(nZoneId));
    }

    [Test]
    public void MainAndRecoveryTransitionsAreExplicitAndConfirmedCannotRollBack()
    {
        ZoneLifecycleFullC2 c2 = C2(); ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleOriginalLease lease = new ZoneLifecycleOriginalLease(identity, ZoneLifecycleLeaseMode.Active, 7);
        ZoneLifecycleOutboxSnapshot never = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1);
        ZoneLifecycleOutboxSnapshot open = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Open, 3, 3, -1);
        ZoneLifecycleOutboxSnapshot sealedOutbox = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Sealed, 3, 3, 3);
        ZoneLifecycleCorrelations none = new ZoneLifecycleCorrelations();
        ZoneLifecycleCorrelations close = new ZoneLifecycleCorrelations("", Id(40));
        List<ZoneLifecycleAuthorityRecord> chain = new List<ZoneLifecycleAuthorityRecord>
        {
            Record(1, ZoneLifecycleAuthorityPhase.ReadyAuthorized, c2, lease, never, none),
            Record(2, ZoneLifecycleAuthorityPhase.CommitIntent, c2, lease, open, none),
            Record(3, ZoneLifecycleAuthorityPhase.Active, c2, lease, open, none),
            Record(4, ZoneLifecycleAuthorityPhase.Active, c2, lease, open, close, ZoneLifecycleOperationIntent.Close),
            Record(5, ZoneLifecycleAuthorityPhase.DrainIntent, c2, lease, open, close, ZoneLifecycleOperationIntent.Close),
            Record(6, ZoneLifecycleAuthorityPhase.Draining, c2, lease, open, close, ZoneLifecycleOperationIntent.Close),
            Record(7, ZoneLifecycleAuthorityPhase.DrainReady, c2, lease, sealedOutbox, close, ZoneLifecycleOperationIntent.Close),
            Record(8, ZoneLifecycleAuthorityPhase.LifecycleIntent, c2, lease, sealedOutbox, close, ZoneLifecycleOperationIntent.Close),
            Record(9, ZoneLifecycleAuthorityPhase.LifecycleRecorded, c2, lease, sealedOutbox, close, ZoneLifecycleOperationIntent.Close),
            Record(10, ZoneLifecycleAuthorityPhase.RetirementAccepted, c2, lease, sealedOutbox, close, ZoneLifecycleOperationIntent.Close),
            Record(11, ZoneLifecycleAuthorityPhase.ReceiptReady, c2, lease, sealedOutbox, close, ZoneLifecycleOperationIntent.Close,
                receipt: new ZoneLifecycleRetirementReceipt(close.RetirementId, "Close", 3, Id(41))),
            Record(12, ZoneLifecycleAuthorityPhase.Confirmed, c2, lease, sealedOutbox, close, ZoneLifecycleOperationIntent.Close,
                receipt: new ZoneLifecycleRetirementReceipt(close.RetirementId, "Close", 3, Id(41)))
        };
        for (int i = 1; i < chain.Count; i++) Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(chain[i - 1], chain[i]), Is.True, i.ToString());
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(chain[11], Record(13, ZoneLifecycleAuthorityPhase.ReceiptReady, c2, lease, sealedOutbox, close, ZoneLifecycleOperationIntent.Close, receipt: new ZoneLifecycleRetirementReceipt(close.RetirementId, "Close", 3, Id(41)))), Is.False);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(chain[2], Record(100, ZoneLifecycleAuthorityPhase.DrainReady, c2, lease, sealedOutbox, close, ZoneLifecycleOperationIntent.Close)), Is.False, "generation magnitude cannot skip phases");

        var recovery = new ZoneLifecycleCorrelations(Id(42));
        var recovered = Record(4, ZoneLifecycleAuthorityPhase.Active, c2, lease, open, recovery,
            recovery: ZoneLifecycleRecoveryAction.RecoveredActiveForDrain);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(chain[2], recovered), Is.True);
        var recoveryClose = Record(5, ZoneLifecycleAuthorityPhase.Active, c2, lease, open,
            new ZoneLifecycleCorrelations(recovery.RecoveryId, Id(43)), ZoneLifecycleOperationIntent.Close,
            ZoneLifecycleRecoveryAction.RecoveryClose);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(recovered, recoveryClose), Is.True);
    }

    [Test]
    public void OutboxSealStateIsBoundToTheLifecyclePhaseAndCancelPath()
    {
        ZoneLifecycleFullC2 c2 = C2(); ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleOriginalLease lease = new ZoneLifecycleOriginalLease(identity, ZoneLifecycleLeaseMode.Active, 7);
        ZoneLifecycleOutboxSnapshot never = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1);
        ZoneLifecycleOutboxSnapshot open = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Open, 3, 3, -1);
        ZoneLifecycleOutboxSnapshot sealedExact = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Sealed, 3, 3, 3);
        ZoneLifecycleOutboxSnapshot sealedUnacknowledged = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Sealed, 3, 2, 3);
        ZoneLifecycleCorrelations close = new ZoneLifecycleCorrelations("", Id(71));
        ZoneLifecycleCorrelations cancel = new ZoneLifecycleCorrelations(Id(72));

        Assert.DoesNotThrow(() => Record(1, ZoneLifecycleAuthorityPhase.ReadyAuthorized, c2, lease, never, new ZoneLifecycleCorrelations()));
        Assert.DoesNotThrow(() => Record(2, ZoneLifecycleAuthorityPhase.CommitIntent, c2, lease, open, new ZoneLifecycleCorrelations()));
        Assert.DoesNotThrow(() => Record(3, ZoneLifecycleAuthorityPhase.Active, c2, lease, open, new ZoneLifecycleCorrelations()));
        Assert.DoesNotThrow(() => Record(4, ZoneLifecycleAuthorityPhase.DrainReady, c2, lease, sealedExact, close, ZoneLifecycleOperationIntent.Close));
        Assert.DoesNotThrow(() => Record(5, ZoneLifecycleAuthorityPhase.LifecycleIntent, c2, lease, never, cancel, ZoneLifecycleOperationIntent.CancelPrepared, ZoneLifecycleRecoveryAction.CancelPrepared));

        Assert.Throws<ArgumentException>(() => Record(1, ZoneLifecycleAuthorityPhase.ReadyAuthorized, c2, lease, open, new ZoneLifecycleCorrelations()));
        Assert.Throws<ArgumentException>(() => Record(2, ZoneLifecycleAuthorityPhase.CommitIntent, c2, lease, sealedExact, new ZoneLifecycleCorrelations()));
        Assert.Throws<ArgumentException>(() => Record(3, ZoneLifecycleAuthorityPhase.Active, c2, lease, sealedExact, new ZoneLifecycleCorrelations()));
        Assert.Throws<ArgumentException>(() => Record(4, ZoneLifecycleAuthorityPhase.DrainReady, c2, lease, open, close, ZoneLifecycleOperationIntent.Close));
        Assert.Throws<ArgumentException>(() => Record(5, ZoneLifecycleAuthorityPhase.LifecycleIntent, c2, lease, sealedUnacknowledged, close, ZoneLifecycleOperationIntent.Close));
        Assert.Throws<ArgumentException>(() => Record(6, ZoneLifecycleAuthorityPhase.LifecycleIntent, c2, lease, open, cancel, ZoneLifecycleOperationIntent.CancelPrepared, ZoneLifecycleRecoveryAction.CancelPrepared));

        ZoneTransferSkillHandoffPayload payload = Handoff(C2Tuple(true, 73), C2Tuple(true, 74), Id(75));
        ZoneLifecycleSignedHandoff handoff = HandoffValue(payload);
        ZoneLifecycleFullC2 destination = ZoneLifecycleAuthorityAdapters.FromTuple(payload.Destination);
        ZoneLifecyclePlacementIdentity destinationIdentity = destination.PlacementIdentity();
        ZoneLifecycleOriginalLease destinationLease = new ZoneLifecycleOriginalLease(destinationIdentity, ZoneLifecycleLeaseMode.Active, 8);
        ZoneLifecycleCorrelations transfer = new ZoneLifecycleCorrelations("", "", handoff.TransferId, handoff.HandoffId, handoff.PayloadHash);
        ZoneLifecycleOutboxSnapshot destinationNever = new ZoneLifecycleOutboxSnapshot(destinationIdentity, ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1);
        ZoneLifecycleOutboxSnapshot destinationOpen = new ZoneLifecycleOutboxSnapshot(destinationIdentity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        Assert.DoesNotThrow(() => Record(7, ZoneLifecycleAuthorityPhase.ReadyAuthorized, destination, destinationLease, destinationNever, transfer, role: ZoneLifecycleAuthorityRole.TransferPrepared, handoff: handoff));
        Assert.Throws<ArgumentException>(() => Record(7, ZoneLifecycleAuthorityPhase.ReadyAuthorized, destination, destinationLease, destinationOpen, transfer, role: ZoneLifecycleAuthorityRole.TransferPrepared, handoff: handoff));

        byte[] encoded = ZoneLifecycleAuthorityCodec.Encode(Record(8, ZoneLifecycleAuthorityPhase.DrainReady, c2, lease, sealedExact, close, ZoneLifecycleOperationIntent.Close));
        encoded[13] = (byte)ZoneLifecycleAuthorityPhase.Active;
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(encoded, out _), Is.False, "codec must reject a sealed Active record");
    }

    [Test]
    public void PermitTombstoneRequiresStrictNextCommandAndRecoveryOnlyReleases()
    {
        ZoneLifecycleFullC2 c2 = C2(); ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleOriginalLease lease = new ZoneLifecycleOriginalLease(identity, ZoneLifecycleLeaseMode.Active, 7);
        ZoneLifecycleOutboxSnapshot open = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        ZoneLifecycleGatherPermit first = Permit(c2, 50, 3, 9);
        ZoneLifecycleGatherPermit second = Permit(c2, 51, 3, 10);
        ZoneLifecycleAuthorityRecord none = Record(1, ZoneLifecycleAuthorityPhase.Active, c2, lease, open, new ZoneLifecycleCorrelations());
        ZoneLifecycleAuthorityRecord grant = Record(2, ZoneLifecycleAuthorityPhase.Active, c2, lease, open, new ZoneLifecycleCorrelations(), permitPhase: ZoneLifecyclePermitPhase.GrantIntent, permit: first);
        ZoneLifecycleAuthorityRecord granted = Record(3, ZoneLifecycleAuthorityPhase.Active, c2, lease, open, new ZoneLifecycleCorrelations(), permitPhase: ZoneLifecyclePermitPhase.Granted, permit: first);
        ZoneLifecycleAuthorityRecord releasing = Record(4, ZoneLifecycleAuthorityPhase.Active, c2, lease, open, new ZoneLifecycleCorrelations(), permitPhase: ZoneLifecyclePermitPhase.ReleaseIntent, permit: first);
        ZoneLifecycleAuthorityRecord released = Record(5, ZoneLifecycleAuthorityPhase.Active, c2, lease, open, new ZoneLifecycleCorrelations(), permitPhase: ZoneLifecyclePermitPhase.Released, permit: first);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(none, grant), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(grant, granted), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(granted, releasing), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(releasing, released), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(released, Record(6, ZoneLifecycleAuthorityPhase.Active, c2, lease, open, new ZoneLifecycleCorrelations(), permitPhase: ZoneLifecyclePermitPhase.GrantIntent, permit: second)), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(released, Record(6, ZoneLifecycleAuthorityPhase.Active, c2, lease, open, new ZoneLifecycleCorrelations(), permitPhase: ZoneLifecyclePermitPhase.GrantIntent, permit: Permit(c2, 52, 3, 8))), Is.False);

        var recovery = new ZoneLifecycleCorrelations(Id(53), Id(54));
        ZoneLifecycleAuthorityRecord recoveryClose = Record(3, ZoneLifecycleAuthorityPhase.Active, c2, lease, open, recovery,
            ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose,
            ZoneLifecyclePermitPhase.GrantIntent, first);
        ZoneLifecycleAuthorityRecord drain = Record(4, ZoneLifecycleAuthorityPhase.DrainIntent, c2, lease, open, recovery,
            ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose,
            ZoneLifecyclePermitPhase.GrantIntent, first);
        ZoneLifecycleAuthorityRecord drainingRelease = Record(5, ZoneLifecycleAuthorityPhase.Draining, c2, lease, open, recovery,
            ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose,
            ZoneLifecyclePermitPhase.ReleaseIntent, first);
        ZoneLifecycleAuthorityRecord drainingReleased = Record(6, ZoneLifecycleAuthorityPhase.Draining, c2, lease, open, recovery,
            ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose,
            ZoneLifecyclePermitPhase.Released, first);
        ZoneLifecycleAuthorityRecord drainReady = Record(7, ZoneLifecycleAuthorityPhase.DrainReady, c2, lease,
            new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Sealed, 0, 0, 0), recovery,
            ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose,
            ZoneLifecyclePermitPhase.Released, first);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(grant, recoveryClose), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(recoveryClose, drain), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(drain, drainingRelease), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(drainingRelease, drainingReleased), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(drainingReleased, drainReady), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(drainingReleased,
            Record(7, ZoneLifecycleAuthorityPhase.Draining, c2, lease, open, recovery,
                ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose,
                ZoneLifecyclePermitPhase.GrantIntent, second)), Is.False, "recovery cannot grant a new permit");
    }

    [Test]
    public void TransferPreparedIsSeparateRoleAndOnlyExactCommitDescends()
    {
        ZoneTransferSkillHandoffPayload payload = Handoff(C2Tuple(true, 60), C2Tuple(true, 61), Id(62));
        ZoneLifecycleSignedHandoff handoff = HandoffValue(payload);
        ZoneLifecycleFullC2 destination = ZoneLifecycleAuthorityAdapters.FromTuple(payload.Destination);
        ZoneLifecyclePlacementIdentity identity = destination.PlacementIdentity();
        ZoneLifecycleOriginalLease lease = new ZoneLifecycleOriginalLease(identity, ZoneLifecycleLeaseMode.Active, 4);
        ZoneLifecycleOutboxSnapshot never = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1);
        ZoneLifecycleCorrelations correlations = new ZoneLifecycleCorrelations("", "", handoff.TransferId, handoff.HandoffId, handoff.PayloadHash);
        ZoneLifecycleAuthorityRecord prepared = Record(1, ZoneLifecycleAuthorityPhase.ReadyAuthorized, destination, lease, never, correlations, role: ZoneLifecycleAuthorityRole.TransferPrepared, handoff: handoff);
        ZoneLifecycleAuthorityRecord committed = Record(2, ZoneLifecycleAuthorityPhase.CommitIntent, destination, lease,
            new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1), correlations,
            role: ZoneLifecycleAuthorityRole.Main, handoff: handoff);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(prepared, committed), Is.True);
        Assert.Throws<ArgumentException>(() => Record(2, ZoneLifecycleAuthorityPhase.Active, destination, lease, never, correlations, role: ZoneLifecycleAuthorityRole.TransferPrepared, handoff: handoff));
    }

    [Test]
    public void TransferCommitClearsOnlyTheExactIncomingOperationCorrelation()
    {
        ZoneTransferSkillHandoffPayload payload = Handoff(C2Tuple(true, 90), C2Tuple(true, 91), Id(92));
        ZoneLifecycleSignedHandoff handoff = HandoffValue(payload);
        ZoneLifecycleFullC2 source = ZoneLifecycleAuthorityAdapters.FromTuple(payload.Source);
        ZoneLifecycleFullC2 destination = ZoneLifecycleAuthorityAdapters.FromTuple(payload.Destination);
        ZoneLifecyclePlacementIdentity identity = destination.PlacementIdentity();
        ZoneLifecycleOriginalLease lease = new ZoneLifecycleOriginalLease(identity, ZoneLifecycleLeaseMode.Active, 11);
        ZoneLifecycleOutboxSnapshot never = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1);
        ZoneLifecycleOutboxSnapshot open = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        ZoneLifecycleCorrelations incoming = new ZoneLifecycleCorrelations("", "", handoff.TransferId, handoff.HandoffId, handoff.PayloadHash);
        ZoneLifecycleAuthorityRecord prepared = Record(1, ZoneLifecycleAuthorityPhase.ReadyAuthorized, destination, lease, never,
            incoming, role: ZoneLifecycleAuthorityRole.TransferPrepared, handoff: handoff);
        ZoneLifecycleAuthorityRecord committed = Record(2, ZoneLifecycleAuthorityPhase.CommitIntent, destination, lease, open,
            incoming, role: ZoneLifecycleAuthorityRole.Main, handoff: handoff);
        ZoneLifecycleAuthorityRecord retained = Record(3, ZoneLifecycleAuthorityPhase.Active, destination, lease, open,
            incoming, role: ZoneLifecycleAuthorityRole.Main, handoff: handoff);
        ZoneLifecycleAuthorityRecord activated = Record(3, ZoneLifecycleAuthorityPhase.Active, destination, lease, open,
            new ZoneLifecycleCorrelations());

        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(prepared, committed), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(committed, retained), Is.True,
            "the existing exact-correlation transition remains legal");
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(committed, activated), Is.True);
        Assert.That(activated.OriginalC2.TransferId, Is.EqualTo(destination.TransferId),
            "clearing the completed operation must not clear how the destination entered the Zone");
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(committed,
            Record(2, ZoneLifecycleAuthorityPhase.Active, destination, lease, open, new ZoneLifecycleCorrelations())), Is.False,
            "a correlation clear still requires a newer durable generation");
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(retained,
            Record(4, ZoneLifecycleAuthorityPhase.Active, destination, lease, open, new ZoneLifecycleCorrelations())), Is.False,
            "an Active-to-Active arbitrary clear is not an activation commit");

        ZoneLifecyclePlacementIdentity sourceIdentity = source.PlacementIdentity();
        ZoneLifecycleOriginalLease sourceLease = new ZoneLifecycleOriginalLease(sourceIdentity, ZoneLifecycleLeaseMode.Active, 12);
        ZoneLifecycleOutboxSnapshot sourceOpen = new ZoneLifecycleOutboxSnapshot(sourceIdentity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        ZoneLifecycleAuthorityRecord sourceCommit = Record(2, ZoneLifecycleAuthorityPhase.CommitIntent, source, sourceLease,
            sourceOpen, incoming, handoff: handoff);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(sourceCommit,
            Record(3, ZoneLifecycleAuthorityPhase.Active, source, sourceLease, sourceOpen, new ZoneLifecycleCorrelations())), Is.False,
            "only the handoff destination may clear an incoming operation");
    }

    [TestCase((int)ZoneLifecyclePermitPhase.None)]
    [TestCase((int)ZoneLifecyclePermitPhase.Granted)]
    [TestCase((int)ZoneLifecyclePermitPhase.ReleaseIntent)]
    public void CleanActiveIntroducesOneOutgoingSwitchAndPreservesThePermit(int permitValue)
    {
        ZoneLifecyclePermitPhase permitPhase = (ZoneLifecyclePermitPhase)permitValue;
        ZoneTransferSkillHandoffPayload payload = Handoff(C2Tuple(false, 100), C2Tuple(true, 101), Id(102));
        ZoneLifecycleSignedHandoff handoff = HandoffValue(payload);
        ZoneLifecycleFullC2 source = ZoneLifecycleAuthorityAdapters.FromTuple(payload.Source);
        ZoneLifecyclePlacementIdentity identity = source.PlacementIdentity();
        ZoneLifecycleOriginalLease lease = new ZoneLifecycleOriginalLease(identity, ZoneLifecycleLeaseMode.Active, 13);
        ZoneLifecycleOutboxSnapshot open = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Open, 2, 2, -1);
        ZoneLifecycleGatherPermit permit = permitPhase == ZoneLifecyclePermitPhase.None ? null : Permit(source, 103, 7, 8);
        ZoneLifecycleCorrelations outgoing = new ZoneLifecycleCorrelations("", Id(104), handoff.TransferId, handoff.HandoffId, handoff.PayloadHash);
        ZoneLifecycleAuthorityRecord active = Record(1, ZoneLifecycleAuthorityPhase.Active, source, lease, open,
            new ZoneLifecycleCorrelations(), permitPhase: permitPhase, permit: permit);
        ZoneLifecycleAuthorityRecord drain = Record(2, ZoneLifecycleAuthorityPhase.DrainIntent, source, lease, open,
            outgoing, ZoneLifecycleOperationIntent.Switch, permitPhase: permitPhase, permit: permit, handoff: handoff);
        ZoneLifecycleAuthorityRecord draining = Record(3, ZoneLifecycleAuthorityPhase.Draining, source, lease, open,
            outgoing, ZoneLifecycleOperationIntent.Switch, permitPhase: permitPhase, permit: permit, handoff: handoff);

        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(active, drain), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(drain, draining), Is.True,
            "the introduced outgoing identity is immutable through later phases");
        Assert.That(drain.LatestPermit, Is.EqualTo(permit));
        ZoneLifecycleOutboxSnapshot sealedOutbox = new ZoneLifecycleOutboxSnapshot(identity,
            ZoneLifecycleOutboxSealState.Sealed, 2, 2, 2);
        if (permitPhase == ZoneLifecyclePermitPhase.None)
        {
            ZoneLifecycleAuthorityRecord readyWithoutPermit = Record(4, ZoneLifecycleAuthorityPhase.DrainReady, source,
                lease, sealedOutbox, outgoing, ZoneLifecycleOperationIntent.Switch, handoff: handoff);
            Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(draining, readyWithoutPermit), Is.True);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => Record(4, ZoneLifecycleAuthorityPhase.DrainReady, source, lease,
                sealedOutbox, outgoing, ZoneLifecycleOperationIntent.Switch, permitPhase: permitPhase, permit: permit,
                handoff: handoff), "DrainReady cannot be represented before the retained permit is Released");

            long releasedGeneration = 4;
            ZoneLifecycleAuthorityRecord releaseIntent = draining;
            if (permitPhase == ZoneLifecyclePermitPhase.Granted)
            {
                releaseIntent = Record(4, ZoneLifecycleAuthorityPhase.Draining, source, lease, open, outgoing,
                    ZoneLifecycleOperationIntent.Switch, permitPhase: ZoneLifecyclePermitPhase.ReleaseIntent,
                    permit: permit, handoff: handoff);
                Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(draining, releaseIntent), Is.True);
                releasedGeneration++;
            }
            ZoneLifecycleAuthorityRecord released = Record(releasedGeneration, ZoneLifecycleAuthorityPhase.Draining,
                source, lease, open, outgoing, ZoneLifecycleOperationIntent.Switch,
                permitPhase: ZoneLifecyclePermitPhase.Released, permit: permit, handoff: handoff);
            Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(releaseIntent, released), Is.True);
            ZoneLifecycleAuthorityRecord ready = Record(releasedGeneration + 1,
                ZoneLifecycleAuthorityPhase.DrainReady, source, lease, sealedOutbox, outgoing,
                ZoneLifecycleOperationIntent.Switch, permitPhase: ZoneLifecyclePermitPhase.Released,
                permit: permit, handoff: handoff);
            Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(released, ready), Is.True);
        }
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(active,
            Record(1, ZoneLifecycleAuthorityPhase.DrainIntent, source, lease, open, outgoing,
                ZoneLifecycleOperationIntent.Switch, permitPhase: permitPhase, permit: permit, handoff: handoff)), Is.False);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(active,
            Record(2, ZoneLifecycleAuthorityPhase.Draining, source, lease, open, outgoing,
                ZoneLifecycleOperationIntent.Switch, permitPhase: permitPhase, permit: permit, handoff: handoff)), Is.False,
            "the outgoing intent cannot skip DrainIntent");
        if (permitPhase == ZoneLifecyclePermitPhase.None)
        {
            Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(active,
                Record(2, ZoneLifecycleAuthorityPhase.DrainIntent, source, lease, open, outgoing,
                    ZoneLifecycleOperationIntent.Switch, permitPhase: ZoneLifecyclePermitPhase.GrantIntent,
                    permit: Permit(source, 105, 7, 9), handoff: handoff)), Is.False,
                "the outgoing intent cannot issue a new permit");
        }
        else
        {
            Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(active,
                Record(2, ZoneLifecycleAuthorityPhase.DrainIntent, source, lease, open, outgoing,
                    ZoneLifecycleOperationIntent.Switch, permitPhase: permitPhase, permit: Permit(source, 105, 7, 9),
                    handoff: handoff)), Is.False, "the transition cannot replace an unresolved permit");
        }

        ZoneTransferSkillHandoffPayload wrongSourcePayload = Handoff(C2Tuple(false, 116), C2Tuple(true, 117, Id(118)), Id(119));
        ZoneLifecycleSignedHandoff wrongSourceHandoff = HandoffValue(wrongSourcePayload);
        ZoneLifecycleCorrelations wrongSourceCorrelation = new ZoneLifecycleCorrelations("", Id(120),
            wrongSourceHandoff.TransferId, wrongSourceHandoff.HandoffId, wrongSourceHandoff.PayloadHash);
        Assert.Throws<ArgumentException>(() => Record(2, ZoneLifecycleAuthorityPhase.DrainIntent, source, lease, open,
            wrongSourceCorrelation, ZoneLifecycleOperationIntent.Switch, permitPhase: permitPhase, permit: permit,
            handoff: wrongSourceHandoff), "the outgoing handoff must bind the immutable source C2");

        ZoneLifecycleCorrelations recovery = new ZoneLifecycleCorrelations(Id(106));
        ZoneLifecycleAuthorityRecord recoveredActive = Record(1, ZoneLifecycleAuthorityPhase.Active, source, lease, open,
            recovery, recovery: ZoneLifecycleRecoveryAction.RecoveredActiveForDrain);
        ZoneLifecycleCorrelations recoveredOutgoing = new ZoneLifecycleCorrelations(recovery.RecoveryId, Id(104),
            handoff.TransferId, handoff.HandoffId, handoff.PayloadHash);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(recoveredActive,
            Record(2, ZoneLifecycleAuthorityPhase.DrainIntent, source, lease, open, recoveredOutgoing,
                ZoneLifecycleOperationIntent.Switch, ZoneLifecycleRecoveryAction.RecoveredActiveForDrain, handoff: handoff)), Is.False,
            "a recovery-owned authority cannot introduce an ordinary Switch");

        ZoneTransferSkillHandoffPayload replacementPayload = Handoff(C2Tuple(false, 100), C2Tuple(true, 107), Id(108));
        ZoneLifecycleSignedHandoff replacement = HandoffValue(replacementPayload);
        ZoneLifecycleCorrelations replacementCorrelation = new ZoneLifecycleCorrelations("", Id(104), replacement.TransferId,
            replacement.HandoffId, replacement.PayloadHash);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(drain,
            Record(3, ZoneLifecycleAuthorityPhase.Draining, source, lease, open, replacementCorrelation,
                ZoneLifecycleOperationIntent.Switch, handoff: replacement)), Is.False,
            "an established outgoing handoff cannot be replaced");

        ZoneTransferSkillHandoffPayload incomingPayload = Handoff(C2Tuple(false, 109), C2Tuple(true, 110), Id(111));
        ZoneLifecycleSignedHandoff incomingHandoff = HandoffValue(incomingPayload);
        ZoneLifecycleCorrelations incomingCorrelation = new ZoneLifecycleCorrelations("", "", incomingHandoff.TransferId,
            incomingHandoff.HandoffId, incomingHandoff.PayloadHash);
        ZoneLifecycleFullC2 activeDestination = ZoneLifecycleAuthorityAdapters.FromTuple(incomingPayload.Destination);
        ZoneLifecyclePlacementIdentity activeDestinationIdentity = activeDestination.PlacementIdentity();
        ZoneLifecycleOriginalLease activeDestinationLease = new ZoneLifecycleOriginalLease(activeDestinationIdentity, ZoneLifecycleLeaseMode.Active, 14);
        ZoneLifecycleOutboxSnapshot activeDestinationOpen = new ZoneLifecycleOutboxSnapshot(activeDestinationIdentity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        ZoneLifecycleAuthorityRecord activeWithIncoming = Record(1, ZoneLifecycleAuthorityPhase.Active, activeDestination,
            activeDestinationLease, activeDestinationOpen,
            incomingCorrelation, handoff: incomingHandoff);
        ZoneTransferSkillHandoffPayload nextPayload = Handoff(incomingPayload.Destination, C2Tuple(true, 112, Id(114)), Id(113));
        ZoneLifecycleSignedHandoff nextHandoff = HandoffValue(nextPayload);
        ZoneLifecycleCorrelations nextCorrelation = new ZoneLifecycleCorrelations("", Id(115), nextHandoff.TransferId,
            nextHandoff.HandoffId, nextHandoff.PayloadHash);
        ZoneLifecycleAuthorityRecord nextDrain = Record(2, ZoneLifecycleAuthorityPhase.DrainIntent, activeDestination,
            activeDestinationLease, activeDestinationOpen, nextCorrelation, ZoneLifecycleOperationIntent.Switch, handoff: nextHandoff);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(activeWithIncoming, nextDrain), Is.False,
            "an uncleared incoming operation cannot be replaced by an outgoing one");
    }

    [Test]
    public void AdaptersRequireTheFormalC2PermitAndVerifiedHandoffAndShareTheOutboxIdentityPath()
    {
        ZoneLifecycleFullC2 c2 = C2(); ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        var outboxIdentity = new ZoneOutboxIdentity(identity.ZoneId, identity.ZoneGeneration, identity.UserId, identity.SessionEpoch, identity.PlacementId);
        string outboxStem = Path.GetFileNameWithoutExtension(new ZoneOutboxStorageLocator(_directory).GetPath(outboxIdentity));
        using (ZoneLifecycleAuthoritySidecar sidecar = Sidecar(c2))
            Assert.That(Path.GetFileNameWithoutExtension(sidecar.PathForTests), Is.EqualTo(outboxStem));

        var permitPacket = new ZoneGatherPermitRequest2Packet
        {
            ProtocolVersion=2, SessionId=c2.SessionId, UserId=c2.UserId, AuthSessionId=c2.AuthSessionId,
            SessionEpoch=c2.SessionEpoch, ConsumerEpoch=c2.ConsumerEpoch, ConsumerClaimId=c2.ConsumerClaimId,
            GatewayInstanceId=c2.GatewayInstanceId, RoutingOwnerFencingToken=c2.RoutingOwnerFencingToken,
            PlacementId=c2.PlacementId, ZoneId=c2.ZoneId, ZoneName=c2.ZoneName, ZoneGeneration=c2.ZoneGeneration,
            AdmissionAttemptId=c2.AdmissionAttemptId, AdmissionPurpose=c2.AdmissionPurpose, TransferId=c2.TransferId,
            PermitId=Id(63), CommandEpoch=1, Sequence=1, Operation="Gather", CommandInputHash=new string('A',64), FrozenRequestByteCount=1
        };
        Assert.That(ZoneLifecycleAuthorityAdapters.FromPermit(permitPacket).OriginalC2, Is.EqualTo(c2));
        permitPacket.Operation = "Inventory";
        Assert.Throws<ArgumentException>(() => ZoneLifecycleAuthorityAdapters.FromPermit(permitPacket));

        ZoneTransferSkillHandoffPayload payload = Handoff(C2Tuple(true, 60), C2Tuple(true, 61), Id(62));
        byte[] key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var packet = new ZoneTransferSkillHandoff2Packet { PayloadBase64=payload.EncodeBase64(), PayloadHash=payload.PayloadHash(), Mac=ZoneTransferHandoffSecret.Sign(payload,key) };
        Assert.That(ZoneLifecycleAuthorityAdapters.FromHandoff(packet, key).PayloadHash, Is.EqualTo(payload.PayloadHash()));
        packet.Mac = new string('b', 64);
        Assert.Throws<ArgumentException>(() => ZoneLifecycleAuthorityAdapters.FromHandoff(packet, key));
    }

    [Test]
    public void PreparedRecoveryCancelHasACompleteOneWayReceiptPath()
    {
        ZoneLifecycleFullC2 c2 = C2(); ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleOriginalLease lease = new ZoneLifecycleOriginalLease(identity, ZoneLifecycleLeaseMode.Recovery, 9);
        ZoneLifecycleOutboxSnapshot never = new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1);
        ZoneLifecycleCorrelations correlations = new ZoneLifecycleCorrelations(Id(65));
        ZoneLifecycleAuthorityRecord ready = Record(1, ZoneLifecycleAuthorityPhase.ReadyAuthorized, c2, lease, never, new ZoneLifecycleCorrelations());
        ZoneLifecycleAuthorityRecord intent = Record(2, ZoneLifecycleAuthorityPhase.LifecycleIntent, c2, lease, never, correlations, ZoneLifecycleOperationIntent.CancelPrepared, ZoneLifecycleRecoveryAction.CancelPrepared);
        ZoneLifecycleAuthorityRecord recorded = Record(3, ZoneLifecycleAuthorityPhase.LifecycleRecorded, c2, lease, never, correlations, ZoneLifecycleOperationIntent.CancelPrepared, ZoneLifecycleRecoveryAction.CancelPrepared);
        ZoneLifecycleAuthorityRecord accepted = Record(4, ZoneLifecycleAuthorityPhase.RetirementAccepted, c2, lease, never, correlations, ZoneLifecycleOperationIntent.CancelPrepared, ZoneLifecycleRecoveryAction.CancelPrepared);
        ZoneLifecycleRetirementReceipt receipt = new ZoneLifecycleRetirementReceipt(correlations.RecoveryId, "CancelPrepared", 0, Id(66));
        ZoneLifecycleAuthorityRecord receiptReady = Record(5, ZoneLifecycleAuthorityPhase.ReceiptReady, c2, lease, never, correlations, ZoneLifecycleOperationIntent.CancelPrepared, ZoneLifecycleRecoveryAction.CancelPrepared, receipt: receipt);
        ZoneLifecycleAuthorityRecord confirmed = Record(6, ZoneLifecycleAuthorityPhase.Confirmed, c2, lease, never, correlations, ZoneLifecycleOperationIntent.CancelPrepared, ZoneLifecycleRecoveryAction.CancelPrepared, receipt: receipt);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(ready, intent), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(intent, recorded), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(recorded, accepted), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(accepted, receiptReady), Is.True);
        Assert.That(ZoneLifecycleAuthorityValidator.IsLegalDescendant(receiptReady, confirmed), Is.True);
    }

    [TestCase(1, 1)]
    [TestCase(2, 1)]
    [TestCase(3, 2)]
    public void CrashAfterEachFlushRecoversOnlyCommittedGeneration(int boundary, long expectedGeneration)
    {
        ZoneLifecycleFullC2 c2 = C2(); FakeLease lease = Lease(c2, 7); ZoneLifecycleAuthorityRecord initial = Initial(c2, lease);
        using (var created = Sidecar(c2)) created.CreateAuthorized(initial, lease);
        var faults = new Faults(boundary, false);
        using (var writer = Sidecar(c2, faults))
        {
            Assert.That(writer.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.Valid));
            Assert.Throws<InjectedCrashException>(() => writer.Persist(Commit(2, c2, lease), lease));
            Assert.Throws<InvalidOperationException>(() => writer.Persist(Commit(2, c2, lease), lease), "any failed persist poisons the writer until recovery reload");
        }
        using var reopened = Sidecar(c2);
        Assert.That(reopened.OpenExisting(out ZoneLifecycleAuthorityRecord loaded), Is.EqualTo(ZoneLifecycleAuthorityLoad.Valid));
        Assert.That(loaded.Generation, Is.EqualTo(expectedGeneration));
    }

    [TestCase(1, (int)ZoneLifecycleAuthorityLoad.RecoveryRequired)]
    [TestCase(2, (int)ZoneLifecycleAuthorityLoad.RecoveryRequired)]
    [TestCase(3, (int)ZoneLifecycleAuthorityLoad.Valid)]
    public void InitialCreateCrashHasNoImplicitReplacement(int boundary, int expectedValue)
    {
        ZoneLifecycleAuthorityLoad expected = (ZoneLifecycleAuthorityLoad)expectedValue;
        ZoneLifecycleFullC2 c2 = C2(); FakeLease lease = Lease(c2, 7);
        using (var writer = Sidecar(c2, new Faults(boundary, false)))
            Assert.Throws<InjectedCrashException>(() => writer.CreateAuthorized(Initial(c2, lease), lease));
        using var reopened = Sidecar(c2);
        Assert.That(reopened.OpenExisting(out ZoneLifecycleAuthorityRecord loaded), Is.EqualTo(expected));
        Assert.That(loaded?.Generation, Is.EqualTo(expected == ZoneLifecycleAuthorityLoad.Valid ? 1 : (long?)null));
    }

    [TestCase(1, 1)]
    [TestCase(2, 1)]
    [TestCase(3, 2)]
    public void LeaseLossIsRecheckedAtEveryDurableBoundary(int boundary, long recoveredGeneration)
    {
        ZoneLifecycleFullC2 c2 = C2(); FakeLease lease = Lease(c2, 7);
        using (var created = Sidecar(c2)) created.CreateAuthorized(Initial(c2, lease), lease);
        lease.Current = true;
        using (var writer = Sidecar(c2, new Faults(boundary, true, lease)))
        {
            Assert.That(writer.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.Valid));
            ZoneLifecycleAuthorityPersistedButFencedException failure = Assert.Throws<ZoneLifecycleAuthorityPersistedButFencedException>(() => writer.Persist(Commit(2, c2, lease), lease));
            Assert.That(failure.Boundary, Is.EqualTo(boundary));
        }
        lease.Current = true;
        using var reopened = Sidecar(c2);
        Assert.That(reopened.OpenExisting(out ZoneLifecycleAuthorityRecord loaded), Is.EqualTo(ZoneLifecycleAuthorityLoad.Valid));
        Assert.That(loaded.Generation, Is.EqualTo(recoveredGeneration));
    }

    [Test]
    public void MissingZeroLengthWrongIdentityAndReparseNeverCreateNewAuthority()
    {
        ZoneLifecycleFullC2 c2 = C2();
        using (var missing = Sidecar(c2)) Assert.That(missing.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.RecoveryRequired));
        using (var zero = Sidecar(c2))
        {
            File.WriteAllBytes(zero.PathForTests, Array.Empty<byte>());
            Assert.That(zero.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.RecoveryRequired));
        }
        File.Delete(SidecarPath(c2));
        FakeLease lease = Lease(c2, 7);
        using (var created = Sidecar(c2)) created.CreateAuthorized(Initial(c2, lease), lease);
        ZoneLifecycleFullC2 other = C2(90);
        using (var otherSidecar = Sidecar(other))
        {
            File.Copy(SidecarPath(c2), otherSidecar.PathForTests);
            Assert.That(otherSidecar.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.HardCorruption));
        }
        using var reparse = new ZoneLifecycleAuthoritySidecar(_directory, c2.PlacementIdentity(), 1,
            ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(1), isReparsePoint: p => p == _directory);
        Assert.That(reparse.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.HardCorruption));
        string ancestor = Directory.GetParent(_directory).FullName;
        using var ancestorReparse = new ZoneLifecycleAuthoritySidecar(_directory, c2.PlacementIdentity(), 1,
            ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(1), isReparsePoint: p => p == ancestor);
        Assert.That(ancestorReparse.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.HardCorruption));
    }

    [Test]
    public void TornFooterFallsBackButCommittedBodyHashFailureDoesNot()
    {
        ZoneLifecycleFullC2 c2 = C2(); FakeLease lease = Lease(c2, 7);
        using (var created = Sidecar(c2)) { created.CreateAuthorized(Initial(c2, lease), lease); created.Persist(Commit(2, c2, lease), lease); }
        string path = SidecarPath(c2); byte[] bytes = File.ReadAllBytes(path);
        bytes[ZoneLifecycleAuthoritySidecar.SlotBytes * 2 - 1] ^= 1; File.WriteAllBytes(path, bytes);
        using (var fallback = Sidecar(c2))
        {
            Assert.That(fallback.OpenExisting(out ZoneLifecycleAuthorityRecord loaded), Is.EqualTo(ZoneLifecycleAuthorityLoad.Valid));
            Assert.That(loaded.Generation, Is.EqualTo(1));
        }
        using (var restore = Sidecar(c2))
        {
            Assert.That(restore.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.Valid));
            restore.Persist(Commit(2, c2, lease), lease);
        }
        bytes = File.ReadAllBytes(path); bytes[ZoneLifecycleAuthoritySidecar.SlotBytes + 64] ^= 1; File.WriteAllBytes(path, bytes);
        using var corrupt = Sidecar(c2);
        Assert.That(corrupt.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.HardCorruption));
    }

    [Test]
    public void ValidFooterOverflowAndConflictingSameGenerationAreHardCorruption()
    {
        ZoneLifecycleFullC2 c2 = C2(); FakeLease lease = Lease(c2, 7);
        using (var created = Sidecar(c2)) created.CreateAuthorized(Initial(c2, lease), lease);
        string path = SidecarPath(c2); byte[] overflow = File.ReadAllBytes(path); int footer = ZoneLifecycleAuthoritySidecar.SlotBytes - 132;
        BinaryPrimitives.WriteInt32BigEndian(overflow.AsSpan(footer + 16, 4), ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes + 1);
        using (SHA256 sha = SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(overflow, footer, 100);
            Buffer.BlockCopy(hash, 0, overflow, footer + 100, hash.Length);
        }
        File.WriteAllBytes(path, overflow);
        using (var invalid = Sidecar(c2)) Assert.That(invalid.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.HardCorruption));

        File.Delete(path);
        using (var main = Sidecar(c2)) { main.CreateAuthorized(Initial(c2, lease), lease); main.Persist(Commit(2, c2, lease), lease); }
        string alternateRoot = Path.Combine(_directory, "alternate"); Directory.CreateDirectory(alternateRoot); string alternatePath;
        using (var alternate = SidecarAt(alternateRoot, c2))
        {
            alternate.CreateAuthorized(Initial(c2, lease), lease);
            ZoneLifecycleAuthorityRecord different = Record(2, ZoneLifecycleAuthorityPhase.CommitIntent, c2,
                new ZoneLifecycleOriginalLease(c2.PlacementIdentity(), lease.Mode, lease.FencingToken),
                new ZoneLifecycleOutboxSnapshot(c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 0, 0, -1),
                new ZoneLifecycleCorrelations(Id(67)));
            alternate.Persist(different, lease); alternatePath = alternate.PathForTests;
        }
        byte[] mainBytes = File.ReadAllBytes(path), alternateBytes = File.ReadAllBytes(alternatePath);
        Buffer.BlockCopy(alternateBytes, ZoneLifecycleAuthoritySidecar.SlotBytes, mainBytes, 0, ZoneLifecycleAuthoritySidecar.SlotBytes);
        File.WriteAllBytes(path, mainBytes);
        using var conflict = Sidecar(c2);
        Assert.That(conflict.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.HardCorruption));
    }

    [Test]
    public void OpenSidecarRetainsTheOperatingSystemWriterLock()
    {
        ZoneLifecycleFullC2 c2 = C2(); FakeLease lease = Lease(c2, 7);
        using (var created = Sidecar(c2)) created.CreateAuthorized(Initial(c2, lease), lease);
        using var first = Sidecar(c2); Assert.That(first.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.Valid));
        using var second = Sidecar(c2); Assert.Throws<IOException>(() => second.OpenExisting(out _));
    }

    [Test]
    public void CheckpointProofRetainsDefensiveCurrentAndPreviousEvidenceWithoutChangingCurrent()
    {
        ZoneLifecycleFullC2 c2 = C2(); FakeLease lease = Lease(c2, 7);
        byte[] expectedCurrent, expectedPrevious;
        using (var writer = Sidecar(c2))
        {
            ZoneLifecycleAuthorityRecord initial = Initial(c2, lease); writer.CreateAuthorized(initial, lease);
            expectedPrevious = ZoneLifecycleAuthorityCodec.Encode(initial);
            ZoneLifecycleAuthorityRecord current = Commit(2, c2, lease); writer.Persist(current, lease);
            expectedCurrent = ZoneLifecycleAuthorityCodec.Encode(current);
            ZoneLifecycleAuthorityCheckpointProof proof = writer.CaptureCheckpointProof();
            Assert.That(proof.CurrentGeneration, Is.EqualTo(2));
            Assert.That(proof.PreviousGeneration, Is.EqualTo(1));
            Assert.That(proof.CurrentBytes, Is.EqualTo(expectedCurrent));
            Assert.That(proof.PreviousBytes, Is.EqualTo(expectedPrevious));
            byte[] changedCurrent = proof.CurrentBytes, changedPrevious = proof.PreviousBytes;
            changedCurrent[0] ^= 1; changedPrevious[0] ^= 1;
            Assert.That(writer.CaptureCheckpointProof().CurrentBytes, Is.EqualTo(expectedCurrent));
            Assert.That(writer.CaptureCheckpointProof().PreviousBytes, Is.EqualTo(expectedPrevious));
            Assert.That(writer.Current.Generation, Is.EqualTo(2));
        }

        using var reopened = Sidecar(c2);
        Assert.That(reopened.OpenExisting(out ZoneLifecycleAuthorityRecord loaded), Is.EqualTo(ZoneLifecycleAuthorityLoad.Valid));
        ZoneLifecycleAuthorityCheckpointProof reopenedProof = reopened.CaptureCheckpointProof();
        Assert.That(loaded.Generation, Is.EqualTo(2));
        Assert.That(reopenedProof.CurrentBytes, Is.EqualTo(expectedCurrent));
        Assert.That(reopenedProof.PreviousBytes, Is.EqualTo(expectedPrevious));
    }

    [Test]
    public void StaleGenerationWrongLeaseAndDiskOverflowAreRejected()
    {
        ZoneLifecycleFullC2 c2 = C2(); FakeLease lease = Lease(c2, 7);
        Assert.Throws<ArgumentOutOfRangeException>(() => ZoneLifecycleAuthoritySidecar.ValidateCapacity(2, ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(2) - 1));
        Assert.That(ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(int.MaxValue), Is.GreaterThan(ZoneLifecycleAuthoritySidecar.FileBytes));
        using var sidecar = Sidecar(c2); sidecar.CreateAuthorized(Initial(c2, lease), lease);
        Assert.Throws<InvalidOperationException>(() => sidecar.Persist(Commit(1, c2, lease), lease));
        FakeLease wrong = Lease(C2(91), 7);
        Assert.Throws<InvalidOperationException>(() => sidecar.Persist(Commit(2, c2, lease), wrong));
    }

    private ZoneLifecycleAuthoritySidecar Sidecar(ZoneLifecycleFullC2 c2, IZoneLifecycleAuthorityWriteFaultInjector faults = null) =>
        new ZoneLifecycleAuthoritySidecar(_directory, c2.PlacementIdentity(), 2, ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(2), faults);
    private static ZoneLifecycleAuthoritySidecar SidecarAt(string root, ZoneLifecycleFullC2 c2) =>
        new ZoneLifecycleAuthoritySidecar(root, c2.PlacementIdentity(), 1, ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(1));
    private string SidecarPath(ZoneLifecycleFullC2 c2) { using var s = Sidecar(c2); return s.PathForTests; }
    private static ZoneLifecycleAuthorityRecord Initial(ZoneLifecycleFullC2 c2, FakeLease lease) => Record(1, ZoneLifecycleAuthorityPhase.ReadyAuthorized, c2,
        new ZoneLifecycleOriginalLease(c2.PlacementIdentity(), lease.Mode, lease.FencingToken), new ZoneLifecycleOutboxSnapshot(c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1), new ZoneLifecycleCorrelations());
    private static ZoneLifecycleAuthorityRecord Commit(long generation, ZoneLifecycleFullC2 c2, FakeLease lease) => Record(generation, ZoneLifecycleAuthorityPhase.CommitIntent, c2,
        new ZoneLifecycleOriginalLease(c2.PlacementIdentity(), lease.Mode, lease.FencingToken), new ZoneLifecycleOutboxSnapshot(c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 0, 0, -1), new ZoneLifecycleCorrelations());

    private static ZoneLifecycleAuthorityRecord Record(long generation, ZoneLifecycleAuthorityPhase phase, ZoneLifecycleFullC2 c2,
        ZoneLifecycleOriginalLease lease, ZoneLifecycleOutboxSnapshot outbox, ZoneLifecycleCorrelations correlations,
        ZoneLifecycleOperationIntent intent = ZoneLifecycleOperationIntent.None, ZoneLifecycleRecoveryAction recovery = ZoneLifecycleRecoveryAction.None,
        ZoneLifecyclePermitPhase permitPhase = ZoneLifecyclePermitPhase.None, ZoneLifecycleGatherPermit permit = null,
        ZoneLifecycleRetirementReceipt receipt = null, ZoneLifecycleAuthorityRole role = ZoneLifecycleAuthorityRole.Main,
        ZoneLifecycleSignedHandoff handoff = null) => new ZoneLifecycleAuthorityRecord(generation, role, phase, permitPhase, intent, recovery, c2, lease, outbox, correlations, receipt, permit, handoff);

    private static ZoneLifecycleGatherPermit Permit(ZoneLifecycleFullC2 c2, int id, long epoch, long sequence) => new ZoneLifecycleGatherPermit(c2, Id(id), epoch, sequence, "Gather", new string('A', 64), 12);
    private static FakeLease Lease(ZoneLifecycleFullC2 c2, long token) => new FakeLease(c2.PlacementIdentity(), ZoneLifecycleLeaseMode.Active, token);
    private static ZoneLifecycleFullC2 C2(int seed = 1) => ZoneLifecycleAuthorityAdapters.FromTuple(C2Tuple(false, seed));
    private static ZoneTransferAdmissionTuple C2Tuple(bool transfer, int seed, string sharedTransfer = null)
    {
        string transferId = transfer ? sharedTransfer ?? Id(70) : string.Empty;
        return new ZoneTransferAdmissionTuple(2, "session", "user", Id(2), 3, 4, Id(3), "gateway", 5,
            Id(seed + 100), Id(seed + 200), "zone", 6, Id(seed + 300), transfer ? "Transfer" : "Initial", transferId);
    }
    private static ZoneTransferSkillHandoffPayload Handoff(ZoneTransferAdmissionTuple source, ZoneTransferAdmissionTuple destination, string handoffId, IEnumerable<ZoneTransferSkillCooldown> cooldowns = null)
    {
        string transfer = destination.TransferId;
        source = new ZoneTransferAdmissionTuple(source.ProtocolVersion, destination.SessionId, destination.UserId, destination.AuthSessionId, destination.SessionEpoch,
            destination.ConsumerEpoch, destination.ConsumerClaimId, destination.GatewayInstanceId, destination.RoutingOwnerFencingToken,
            source.PlacementId, source.ZoneId, source.ZoneName, source.ZoneGeneration, source.AdmissionAttemptId, source.AdmissionPurpose, source.TransferId);
        return new ZoneTransferSkillHandoffPayload(handoffId, transfer, source, destination, cooldowns ?? Array.Empty<ZoneTransferSkillCooldown>());
    }
    private static ZoneLifecycleSignedHandoff HandoffValue(ZoneTransferSkillHandoffPayload payload)
    {
        byte[] key = Enumerable.Repeat((byte)0x5a, 32).ToArray();
        return ZoneLifecycleAuthorityAdapters.FromHandoff(new ZoneTransferSkillHandoff2Packet { PayloadBase64 = payload.EncodeBase64(), PayloadHash = payload.PayloadHash(), Mac = ZoneTransferHandoffSecret.Sign(payload, key) }, key);
    }

    private static ZoneTransferSkillHandoffPayload MaximumHandoff()
    {
        string text = new string('x', 128), transfer = Id(80);
        var source = new ZoneTransferAdmissionTuple(2, text, text, Id(81), long.MaxValue, long.MaxValue, Id(82), text, long.MaxValue, Id(83), Id(84), text, long.MaxValue, Id(85), "Transfer", transfer);
        var destination = new ZoneTransferAdmissionTuple(2, text, text, Id(81), long.MaxValue, long.MaxValue, Id(82), text, long.MaxValue, Id(86), Id(87), text, long.MaxValue, Id(88), "Transfer", transfer);
        ZoneTransferSkillHandoffPayload empty = Handoff(source, destination, Id(89));
        int count = 256, requiredCharacters = ZoneLifecycleHandoffCanonical.MaximumEncodedBytes - empty.CanonicalBytes().Length - count * 12;
        Assert.That(requiredCharacters, Is.InRange(count * 4, count * 128));
        var cooldowns = new List<ZoneTransferSkillCooldown>(count); int remaining = requiredCharacters - count * 4;
        for (int i = 0; i < count; i++) { int extra = Math.Min(124, remaining); remaining -= extra; cooldowns.Add(new ZoneTransferSkillCooldown(i.ToString("D3") + ":" + new string('x', extra), long.MaxValue % 3_600_001)); }
        Assert.That(remaining, Is.Zero);
        return Handoff(source, destination, Id(89), cooldowns);
    }
    private static string Id(int value) => new Guid(value, 0, 0, new byte[8]).ToString("D");

    private sealed class FakeLease : IZoneLifecycleAuthorityLease
    {
        internal FakeLease(ZoneLifecyclePlacementIdentity identity, ZoneLifecycleLeaseMode mode, long token) { Identity = identity; Mode = mode; FencingToken = token; }
        public ZoneLifecyclePlacementIdentity Identity { get; } public ZoneLifecycleLeaseMode Mode { get; }
        public long FencingToken { get; } public bool IsCurrent => Current; internal bool Current = true;
    }
    private sealed class Faults : IZoneLifecycleAuthorityWriteFaultInjector
    {
        private readonly int _boundary; private readonly bool _fence; private readonly FakeLease _lease;
        internal Faults(int boundary, bool fence, FakeLease lease = null) { _boundary = boundary; _fence = fence; _lease = lease; }
        public void AfterFlush(int boundary) { if (boundary != _boundary) return; if (_fence) _lease.Current = false; else throw new InjectedCrashException(); }
    }
    private sealed class InjectedCrashException : IOException { }
}
