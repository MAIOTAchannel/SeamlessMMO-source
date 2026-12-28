using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;

public sealed class ZoneLifecycleRecoveryDiscoveryTests
{
    private string _authorityRoot;
    private string _outboxRoot;

    [SetUp]
    public void SetUp()
    {
        string root = Path.Combine(Path.GetTempPath(), "zone-lifecycle-recovery-discovery-" + Guid.NewGuid().ToString("N"));
        _authorityRoot = Path.Combine(root, "authority");
        _outboxRoot = Path.Combine(root, "outbox");
        Directory.CreateDirectory(_authorityRoot);
        Directory.CreateDirectory(_outboxRoot);
    }

    [TearDown]
    public void TearDown()
    {
        string root = Directory.GetParent(_authorityRoot)?.FullName;
        if (root != null && Directory.Exists(root)) Directory.Delete(root, true);
    }

    [Test]
    public void DiscoversCurrentAndPreviousWithCanonicalIdentityAndClosesEveryProbeHandle()
    {
        ZoneLifecycleFullC2 c2 = C2();
        string authorityPath = WriteAuthority(c2, 2);
        string outboxPath = WriteOutboxHint(c2);

        ZoneLifecycleRecoveryDiscoveryResult result = Discovery(2).Discover(c2.ZoneId, c2.ZoneName, c2.ZoneGeneration);

        Assert.That(result.Status, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryStatus.Complete));
        Assert.That(result.ChargedEntries, Is.EqualTo(1));
        Assert.That(result.ReadBytes, Is.EqualTo(ZoneLifecycleAuthoritySidecar.FileBytes));
        Assert.That(result.Diagnostics, Is.Empty);
        Assert.That(result.Candidates, Has.Length.EqualTo(1));
        ZoneLifecycleRecoveryDiscoveryCandidate candidate = result.Candidates[0];
        Assert.That(candidate.Kind, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryKind.Recoverable));
        Assert.That(candidate.AuthorityPath, Is.EqualTo(authorityPath));
        Assert.That(candidate.OutboxPath, Is.EqualTo(outboxPath));
        Assert.That(candidate.OriginalAuthorityKey, Is.EqualTo(ZoneLifecycleRecoveryOriginalAuthorityKey.Compute(c2)));
        Assert.That(candidate.Current.Generation, Is.EqualTo(2));
        Assert.That(candidate.Checkpoint.HasPrevious, Is.True);
        Assert.That(candidate.Checkpoint.PreviousGeneration, Is.EqualTo(1));
        Assert.That(Path.GetFileNameWithoutExtension(authorityPath), Is.EqualTo(candidate.StorageIdentitySha256));
        Assert.DoesNotThrow(() =>
        {
            using var authority = new FileStream(authorityPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var outbox = new FileStream(outboxPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        });
    }

    [Test]
    public void SecondLaunchWithAnNFormatZoneManagerZoneIdMatchesItsOwnPersistedLineageInsteadOfGoingUnavailable()
    {
        // Simulates a ZoneServer restart: on the first launch a checkpoint was persisted to disk for a zone
        // registered under ZoneManager's "N"-format id; on the second launch (this call) ZoneManager hands out the
        // same "N" id again and Discover() must match it against what is already on disk. Before this fix, C2's
        // zone id was decoded back from storage in canonical "D" form regardless of how it was written, so this
        // exact scenario (persisted "N" vs. live "N") tripped the `c2.ZoneId != zoneId` lineage-mismatch check and
        // the barrier went to LineageUnavailable forever, even though it is the very same zone and generation.
        string nZoneId = Guid.NewGuid().ToString("N");
        ZoneLifecycleFullC2 c2 = C2(1, nZoneId, "zone", 6);
        WriteAuthority(c2, 1);
        WriteOutboxHint(c2);

        ZoneLifecycleRecoveryDiscoveryResult result = Discovery(2).Discover(nZoneId, c2.ZoneName, c2.ZoneGeneration);

        Assert.That(result.Status, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryStatus.Complete));
        Assert.That(result.Diagnostics, Is.Empty, "a matching N-format lineage must not be flagged as foreign or mismatched");
        Assert.That(result.Candidates, Has.Length.EqualTo(1));
        Assert.That(result.Candidates[0].Current.OriginalC2.ZoneId, Is.EqualTo(nZoneId));
    }

    [Test]
    public void ConfirmedWithoutRecoveryIdIsOnlyATerminalCleanupHint()
    {
        ZoneLifecycleFullC2 c2 = C2();
        WriteConfirmedAuthority(c2);
        WriteOutboxHint(c2);

        ZoneLifecycleRecoveryDiscoveryResult result = Discovery(1).Discover(c2.ZoneId, c2.ZoneName, c2.ZoneGeneration);

        Assert.That(result.Status, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryStatus.Complete));
        Assert.That(result.Candidates, Has.Length.EqualTo(1));
        Assert.That(result.Candidates[0].Kind, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryKind.TerminalCleanup));
        Assert.That(result.Candidates[0].Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Confirmed));
        Assert.That(result.Candidates[0].Current.Correlations.RecoveryId, Is.Empty);
    }

    [Test]
    public void MaxPlusOneChargesEveryLifecycleChildBeforeParsingItsName()
    {
        File.WriteAllBytes(Path.Combine(_authorityRoot, "bad.lifecycle"), Array.Empty<byte>());
        File.WriteAllBytes(Path.Combine(_authorityRoot, new string('A', 64) + ".LIFECYCLE"), Array.Empty<byte>());
        File.WriteAllBytes(Path.Combine(_authorityRoot, "ignored.txt"), Array.Empty<byte>());

        ZoneLifecycleRecoveryDiscoveryResult result = Discovery(1).Discover(Id(200), "zone", 6);

        Assert.That(result.Status, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryStatus.CapacityExceeded));
        Assert.That(result.ChargedEntries, Is.EqualTo(2));
        Assert.That(result.Candidates, Is.Empty);
        Assert.That(result.Diagnostics, Is.Empty, "an overflow result never exposes a partial scan");
    }

    [Test]
    public void AggregateReadBudgetRejectsASecondValidSizedSidecarWithoutReturningAPartialCandidate()
    {
        ZoneLifecycleFullC2 first = C2(1), second = C2(20);
        WriteAuthority(first, 1); WriteOutboxHint(first);
        WriteAuthority(second, 1); WriteOutboxHint(second);

        ZoneLifecycleRecoveryDiscoveryResult result = Discovery(2, ZoneLifecycleAuthoritySidecar.FileBytes)
            .Discover(first.ZoneId, first.ZoneName, first.ZoneGeneration);

        Assert.That(result.Status, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryStatus.CapacityExceeded));
        Assert.That(result.ChargedEntries, Is.EqualTo(2));
        Assert.That(result.ReadBytes, Is.EqualTo(ZoneLifecycleAuthoritySidecar.FileBytes));
        Assert.That(result.Candidates, Is.Empty);
    }

    [TestCase("truncated", (int)ZoneLifecycleRecoveryDiscoveryDiagnosticKind.InvalidFileSize)]
    [TestCase("corrupt-header", (int)ZoneLifecycleRecoveryDiscoveryDiagnosticKind.InvalidAuthority)]
    [TestCase("wrong-name", (int)ZoneLifecycleRecoveryDiscoveryDiagnosticKind.InvalidAuthority)]
    [TestCase("missing-outbox", (int)ZoneLifecycleRecoveryDiscoveryDiagnosticKind.MissingOrUnsafeOutbox)]
    [TestCase("lock-directory", (int)ZoneLifecycleRecoveryDiscoveryDiagnosticKind.MissingOrUnsafeOutbox)]
    public void InvalidOrAmbiguousStorageIsRetainedAsABoundedHintWithNoCandidate(string mutation,
        int expectedValue)
    {
        ZoneLifecycleFullC2 c2 = C2();
        string path = WriteAuthority(c2, 1);
        string outbox = WriteOutboxHint(c2);
        if (mutation == "truncated") File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        else if (mutation == "corrupt-header")
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            int value = stream.ReadByte();
            stream.Position = 0;
            stream.WriteByte((byte)(value ^ byte.MaxValue));
            stream.Flush(true);
        }
        else if (mutation == "wrong-name")
        {
            string renamed = Path.Combine(_authorityRoot, new string('0', 64) + ".lifecycle");
            File.Move(path, renamed); path = renamed;
        }
        else if (mutation == "missing-outbox") File.Delete(outbox);
        else Directory.CreateDirectory(outbox + ".lock");

        ZoneLifecycleRecoveryDiscoveryResult result = Discovery(1).Discover(c2.ZoneId, c2.ZoneName, c2.ZoneGeneration);

        Assert.That(result.Status, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryStatus.Complete));
        Assert.That(result.Candidates, Is.Empty);
        Assert.That(result.Diagnostics, Has.Length.EqualTo(1));
        Assert.That(result.Diagnostics[0].Kind,
            Is.EqualTo((ZoneLifecycleRecoveryDiscoveryDiagnosticKind)expectedValue));
        Assert.That(File.Exists(path), Is.True, "discovery does not delete ambiguous storage");
    }

    [Test]
    public void StableLineageAcceptsEarlierOriginalGenerationsUpToTheCurrentRegistration()
    {
        ZoneLifecycleFullC2 c2 = C2();
        WriteAuthority(c2, 2); WriteOutboxHint(c2);

        foreach (long current in new[] { c2.ZoneGeneration, c2.ZoneGeneration + 1, c2.ZoneGeneration + 40 })
        {
            ZoneLifecycleRecoveryDiscoveryResult result = Discovery(2).Discover(c2.ZoneId, c2.ZoneName, current);
            Assert.That(result.Status, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryStatus.Complete), current.ToString());
            Assert.That(result.Diagnostics, Is.Empty);
            Assert.That(result.Candidates, Has.Length.EqualTo(1));
            Assert.That(result.Candidates[0].Current.OriginalC2.ZoneGeneration, Is.EqualTo(c2.ZoneGeneration),
                "the original generation stays the immutable outbox and lease fence");
        }
    }

    [TestCase("future-generation")]
    [TestCase("other-lineage")]
    public void SameNameLineageMismatchFailsClosedWithoutCandidatesEvenNextToAValidOne(string mismatch)
    {
        ZoneLifecycleFullC2 valid = C2();
        WriteAuthority(valid, 1); WriteOutboxHint(valid);
        ZoneLifecycleFullC2 suspect = mismatch == "future-generation"
            ? C2(2, valid.ZoneId, valid.ZoneName, valid.ZoneGeneration + 1)
            : C2(2, Id(901), valid.ZoneName, valid.ZoneGeneration);
        string suspectPath = WriteAuthority(suspect, 1); WriteOutboxHint(suspect);
        ZoneLifecycleFullC2 foreign = C2(3, Id(902), "other-zone", 1);
        WriteAuthority(foreign, 1); WriteOutboxHint(foreign);

        ZoneLifecycleRecoveryDiscoveryResult result = Discovery(3).Discover(valid.ZoneId, valid.ZoneName, valid.ZoneGeneration);

        Assert.That(result.Status, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryStatus.LineageUnavailable));
        Assert.That(result.ChargedEntries, Is.EqualTo(3));
        Assert.That(result.Candidates, Is.Empty, "a lineage mismatch suppresses every candidate until it is resolved");
        Assert.That(result.Diagnostics.Select(value => value.Kind), Is.EquivalentTo(new[]
        {
            ZoneLifecycleRecoveryDiscoveryDiagnosticKind.LineageMismatch,
            ZoneLifecycleRecoveryDiscoveryDiagnosticKind.ForeignZone
        }));
        Assert.That(result.Diagnostics.Single(value => value.Kind == ZoneLifecycleRecoveryDiscoveryDiagnosticKind.LineageMismatch)
            .FileName, Is.EqualTo(Path.GetFileName(suspectPath)));
    }

    [Test]
    public void ForeignZoneAndMalformedCanonicalCaseRemainBoundedAndCannotBecomeCandidates()
    {
        ZoneLifecycleFullC2 foreign = C2();
        string valid = WriteAuthority(foreign, 1); WriteOutboxHint(foreign);
        ZoneLifecycleFullC2 malformed = C2(2);
        string lowercase = WriteAuthority(malformed, 1);
        string temporary = Path.Combine(_authorityRoot, "case-only-rename.tmp");
        File.Move(lowercase, temporary);
        string upper = Path.Combine(_authorityRoot,
            Path.GetFileNameWithoutExtension(lowercase).ToUpperInvariant() + ".LIFECYCLE");
        File.Move(temporary, upper);

        ZoneLifecycleRecoveryDiscoveryResult result = Discovery(2).Discover(Id(900), "other-zone", 99);

        Assert.That(result.Status, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryStatus.Complete));
        Assert.That(result.ChargedEntries, Is.EqualTo(2));
        Assert.That(result.Candidates, Is.Empty);
        Assert.That(result.Diagnostics.Select(value => value.Kind), Is.EquivalentTo(new[]
        {
            ZoneLifecycleRecoveryDiscoveryDiagnosticKind.ForeignZone,
            ZoneLifecycleRecoveryDiscoveryDiagnosticKind.MalformedName
        }));
        Assert.That(result.Diagnostics.All(value => value.FileName.Length <=
            ZoneLifecycleRecoveryDiscovery.MaximumDiagnosticNameCharacters), Is.True);
    }

    [Test]
    public void RootAuthorityAndOutboxReparseChecksFailClosedBeforeCandidatePublication()
    {
        ZoneLifecycleFullC2 c2 = C2();
        string authority = WriteAuthority(c2, 1);
        string outbox = WriteOutboxHint(c2);

        ZoneLifecycleRecoveryDiscoveryResult rootUnsafe = Discovery(1,
            ZoneLifecycleAuthoritySidecar.FileBytes, path => SamePath(path, _authorityRoot))
            .Discover(c2.ZoneId, c2.ZoneName, c2.ZoneGeneration);
        Assert.That(rootUnsafe.Status, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryStatus.UnsafeRoot));
        Assert.That(rootUnsafe.Candidates, Is.Empty);

        ZoneLifecycleRecoveryDiscoveryResult authorityUnsafe = Discovery(1,
            ZoneLifecycleAuthoritySidecar.FileBytes, path => SamePath(path, authority))
            .Discover(c2.ZoneId, c2.ZoneName, c2.ZoneGeneration);
        Assert.That(authorityUnsafe.Status, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryStatus.Complete));
        Assert.That(authorityUnsafe.Candidates, Is.Empty);
        Assert.That(authorityUnsafe.Diagnostics.Single().Kind,
            Is.EqualTo(ZoneLifecycleRecoveryDiscoveryDiagnosticKind.ReparsePoint));

        ZoneLifecycleRecoveryDiscoveryResult outboxUnsafe = Discovery(1,
            ZoneLifecycleAuthoritySidecar.FileBytes, path => SamePath(path, outbox))
            .Discover(c2.ZoneId, c2.ZoneName, c2.ZoneGeneration);
        Assert.That(outboxUnsafe.Status, Is.EqualTo(ZoneLifecycleRecoveryDiscoveryStatus.Complete));
        Assert.That(outboxUnsafe.Candidates, Is.Empty);
        Assert.That(outboxUnsafe.Diagnostics.Single().Kind,
            Is.EqualTo(ZoneLifecycleRecoveryDiscoveryDiagnosticKind.MissingOrUnsafeOutbox));
    }

    private ZoneLifecycleRecoveryDiscovery Discovery(int maximumCandidates,
        long? maximumReadBytes = null, Func<string, bool> isReparsePoint = null) =>
        new ZoneLifecycleRecoveryDiscovery(_authorityRoot, new ZoneOutboxStorageLocator(_outboxRoot),
            maximumCandidates, maximumReadBytes ?? ZoneLifecycleAuthoritySidecar.FileBytes * maximumCandidates,
            isReparsePoint);

    private string WriteAuthority(ZoneLifecycleFullC2 c2, int generations)
    {
        FakeLease lease = new FakeLease(c2.PlacementIdentity());
        string path;
        using (var sidecar = new ZoneLifecycleAuthoritySidecar(_authorityRoot, c2.PlacementIdentity(), 8,
            ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(8)))
        {
            path = sidecar.PathForTests;
            ZoneLifecycleAuthorityRecord initial = Record(1, ZoneLifecycleAuthorityPhase.ReadyAuthorized,
                c2, lease, Never(c2), new ZoneLifecycleCorrelations());
            sidecar.CreateAuthorized(initial, lease);
            if (generations > 1)
                sidecar.Persist(Record(2, ZoneLifecycleAuthorityPhase.CommitIntent, c2, lease,
                    Open(c2), new ZoneLifecycleCorrelations()), lease);
        }
        return path;
    }

    private void WriteConfirmedAuthority(ZoneLifecycleFullC2 c2)
    {
        FakeLease lease = new FakeLease(c2.PlacementIdentity());
        using var sidecar = new ZoneLifecycleAuthoritySidecar(_authorityRoot, c2.PlacementIdentity(), 8,
            ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(8));
        ZoneLifecycleCorrelations none = new ZoneLifecycleCorrelations();
        ZoneLifecycleCorrelations closing = new ZoneLifecycleCorrelations(retirementId: Id(700));
        sidecar.CreateAuthorized(Record(1, ZoneLifecycleAuthorityPhase.ReadyAuthorized, c2, lease,
            Never(c2), none), lease);
        sidecar.Persist(Record(2, ZoneLifecycleAuthorityPhase.CommitIntent, c2, lease, Open(c2), none), lease);
        sidecar.Persist(Record(3, ZoneLifecycleAuthorityPhase.Active, c2, lease, Open(c2), none), lease);
        sidecar.Persist(Record(4, ZoneLifecycleAuthorityPhase.DrainIntent, c2, lease, Open(c2), closing,
            ZoneLifecycleOperationIntent.Close), lease);
        sidecar.Persist(Record(5, ZoneLifecycleAuthorityPhase.Draining, c2, lease, Sealed(c2), closing,
            ZoneLifecycleOperationIntent.Close), lease);
        sidecar.Persist(Record(6, ZoneLifecycleAuthorityPhase.DrainReady, c2, lease, Sealed(c2), closing,
            ZoneLifecycleOperationIntent.Close), lease);
        sidecar.Persist(Record(7, ZoneLifecycleAuthorityPhase.LifecycleIntent, c2, lease, Sealed(c2), closing,
            ZoneLifecycleOperationIntent.Close), lease);
        sidecar.Persist(Record(8, ZoneLifecycleAuthorityPhase.LifecycleRecorded, c2, lease, Sealed(c2), closing,
            ZoneLifecycleOperationIntent.Close), lease);
        sidecar.Persist(Record(9, ZoneLifecycleAuthorityPhase.RetirementAccepted, c2, lease, Sealed(c2), closing,
            ZoneLifecycleOperationIntent.Close), lease);
        var receipt = new ZoneLifecycleRetirementReceipt(closing.RetirementId, "Close", 0, Id(701));
        sidecar.Persist(Record(10, ZoneLifecycleAuthorityPhase.ReceiptReady, c2, lease, Sealed(c2), closing,
            ZoneLifecycleOperationIntent.Close, receipt), lease);
        sidecar.Persist(Record(11, ZoneLifecycleAuthorityPhase.Confirmed, c2, lease, Sealed(c2), closing,
            ZoneLifecycleOperationIntent.Close, receipt), lease);
    }

    private string WriteOutboxHint(ZoneLifecycleFullC2 c2)
    {
        var identity = new ZoneOutboxIdentity(c2.ZoneId, c2.ZoneGeneration,
            c2.UserId, c2.SessionEpoch, c2.PlacementId);
        string path = new ZoneOutboxStorageLocator(_outboxRoot).GetPath(identity);
        File.WriteAllBytes(path, Array.Empty<byte>());
        return path;
    }

    private static ZoneLifecycleAuthorityRecord Record(long generation, ZoneLifecycleAuthorityPhase phase,
        ZoneLifecycleFullC2 c2, FakeLease lease, ZoneLifecycleOutboxSnapshot outbox,
        ZoneLifecycleCorrelations correlations, ZoneLifecycleOperationIntent intent = ZoneLifecycleOperationIntent.None,
        ZoneLifecycleRetirementReceipt receipt = null) =>
        new ZoneLifecycleAuthorityRecord(generation, ZoneLifecycleAuthorityRole.Main, phase,
            ZoneLifecyclePermitPhase.None, intent, ZoneLifecycleRecoveryAction.None, c2,
            new ZoneLifecycleOriginalLease(c2.PlacementIdentity(), lease.Mode, lease.FencingToken),
            outbox, correlations, receipt);

    private static ZoneLifecycleOutboxSnapshot Never(ZoneLifecycleFullC2 c2) =>
        new ZoneLifecycleOutboxSnapshot(c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1);
    private static ZoneLifecycleOutboxSnapshot Open(ZoneLifecycleFullC2 c2) =>
        new ZoneLifecycleOutboxSnapshot(c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
    private static ZoneLifecycleOutboxSnapshot Sealed(ZoneLifecycleFullC2 c2) =>
        new ZoneLifecycleOutboxSnapshot(c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Sealed, 0, 0, 0);

    private static ZoneLifecycleFullC2 C2(int seed = 1) => C2(seed, Id(200), "zone", 6);
    private static ZoneLifecycleFullC2 C2(int seed, string zoneId, string zoneName, long zoneGeneration) =>
        ZoneLifecycleAuthorityAdapters.FromTuple(new ZoneTransferAdmissionTuple(2, "session", "user-" + seed,
            Id(2), 3, 4, Id(3), "gateway", 5, Id(seed + 100), zoneId, zoneName, zoneGeneration, Id(seed + 300),
            "Initial", string.Empty));
    private static string Id(int value) => new Guid(value, 0, 0, new byte[8]).ToString("D");
    private static bool SamePath(string left, string right) => string.Equals(Path.GetFullPath(left),
        Path.GetFullPath(right), Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed class FakeLease : IZoneLifecycleAuthorityLease
    {
        internal FakeLease(ZoneLifecyclePlacementIdentity identity) { Identity = identity; }
        public ZoneLifecyclePlacementIdentity Identity { get; }
        public ZoneLifecycleLeaseMode Mode => ZoneLifecycleLeaseMode.Active;
        public long FencingToken => 9;
        public bool IsCurrent => true;
    }
}
