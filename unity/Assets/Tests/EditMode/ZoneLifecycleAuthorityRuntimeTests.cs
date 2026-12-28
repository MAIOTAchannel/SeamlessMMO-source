using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using LiteNetLib.Utils;
using NUnit.Framework;
using Seamless.LifecycleRecovery;
using Seamless.ZoneProgress;

public sealed class ZoneLifecycleAuthorityRuntimeTests
{
    private string _directory;
    private ZoneLifecycleFullC2 _c2;
    private ZoneOutboxIdentity _identity;
    private ZoneOutboxLimits _limits;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "zone-lifecycle-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _c2 = new ZoneLifecycleFullC2(2, "session", "user", Id(1), 2, 3, Id(2), "gateway", 4,
            Id(3), Id(4), "zone", 5, Id(5), "Initial", string.Empty);
        _identity = new ZoneOutboxIdentity(_c2.ZoneId, _c2.ZoneGeneration, _c2.UserId, _c2.SessionEpoch, _c2.PlacementId);
        _limits = new ZoneOutboxLimits(8, 4096, TimeSpan.FromMinutes(5), 65536);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public void AuthorizedOpenFlushesAuthorityBeforeCreatingOutbox(int boundary)
    {
        var provider = new Provider { LifecycleFaults = new LifecycleCrash(boundary) };
        var runtime = Runtime(provider); string outboxPath = OutboxPath();
        var completions = new List<ZonePlacementOutboxCompletion>();
        Assert.That(runtime.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => completions.Add(c)), Is.True);
        DrainUntil(runtime, () => completions.Count == 1);
        Assert.That(completions[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(File.Exists(outboxPath), Is.False, "no outbox effect may precede all three authority flushes");
        Assert.That(runtime.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed));
        Shutdown(runtime);
    }

    [Test]
    public void AuthorizedOpenReturnsRealFileBackedAuthorityAndLegacyOpenRemainsAvailable()
    {
        var provider = new Provider(); var runtime = Runtime(provider);
        string outboxPath = OutboxPath(); ZoneLifecycleAuthorityHandle authority = null;
        Assert.That(runtime.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => authority = c.Authority), Is.True);
        DrainUntil(runtime, () => authority != null);
        Assert.That(authority.Current.Generation, Is.EqualTo(1));
        Assert.That(authority.Current.OriginalC2, Is.EqualTo(_c2));
        Assert.That(File.Exists(outboxPath), Is.True);
        Assert.That(authority.CaptureCheckpointProof().HasPrevious, Is.False);
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("before-active"), DateTime.UtcNow), Is.False);
        Assert.That(runtime.TryReserveOperationPermit(_identity.PlacementId, 16, out _), Is.False);
        Assert.That(runtime.TryBeginNormalCloseDrain(_identity.PlacementId), Is.False);
        Assert.That(runtime.RequestSeal(_identity.PlacementId), Is.False);
        Assert.That(runtime.RequestClose(_identity.PlacementId), Is.False);
        Shutdown(runtime);

        var canonicalProvider = new Provider(); var canonicalRuntime = Runtime(canonicalProvider);
        Assert.Throws<ArgumentException>(() => canonicalRuntime.TryOpenAuthorized(Authorized(), _limits,
            Path.Combine(_directory, "caller-selected.outbox")));
        Shutdown(canonicalRuntime);

        var legacyProvider = new Provider(); var legacy = Runtime(legacyProvider);
        var other = new ZoneOutboxIdentity(Id(20), 5, "other", 2, Id(21));
        bool opened = false;
        Assert.That(legacy.TryOpen(other, _limits, Path.Combine(_directory, "legacy.outbox"), ZonePlacementOpenMode.CreateNew,
            ZoneOutboxOwnershipMode.Active, c => opened = c.Kind == ZonePlacementOutboxCompletionKind.OpenSucceeded), Is.True);
        DrainUntil(legacy, () => opened); Shutdown(legacy);
    }

    [Test]
    public void RecoveryNeverCreatesMissingMetadataOrMissingOutbox()
    {
        string outboxPath = OutboxPath();
        var legacyProvider = new Provider(); var legacy = Runtime(legacyProvider); bool legacyOpened = false;
        Assert.That(legacy.TryOpen(_identity, _limits, outboxPath, ZonePlacementOpenMode.CreateNew,
            ZoneOutboxOwnershipMode.Active, c => legacyOpened = c.Kind == ZonePlacementOutboxCompletionKind.OpenSucceeded), Is.True);
        DrainUntil(legacy, () => legacyOpened); Shutdown(legacy);
        byte[] existingOutbox = File.ReadAllBytes(outboxPath);

        var recoveryProvider = new Provider(); var recovery = Runtime(recoveryProvider); ZonePlacementOutboxCompletion missingMetadata = null;
        Assert.That(recovery.TryOpenRecovery(Recovery(1, new string('a', 64)), _limits, outboxPath, c => missingMetadata = c), Is.True);
        DrainUntil(recovery, () => missingMetadata != null);
        Assert.That(missingMetadata.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(missingMetadata.Error, Is.TypeOf<ZoneLifecycleAuthorityOpenException>());
        Assert.That(((ZoneLifecycleAuthorityOpenException)missingMetadata.Error).Result, Is.EqualTo(ZoneLifecycleAuthorityLoad.RecoveryRequired));
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(existingOutbox));
        Shutdown(recovery);

        File.Delete(outboxPath);
        var createProvider = new Provider(); var create = Runtime(createProvider); ZoneLifecycleAuthorityHandle created = null;
        string secondOutbox = OutboxPath();
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, secondOutbox, c => created = c.Authority), Is.True);
        DrainUntil(create, () => created != null);
        ZoneLifecycleAuthorityCheckpointProof proof = created.CaptureCheckpointProof(); Shutdown(create); File.Delete(secondOutbox);

        var missingOutboxProvider = new Provider(); var missingOutboxRuntime = Runtime(missingOutboxProvider); ZonePlacementOutboxCompletion missingOutbox = null;
        Assert.That(missingOutboxRuntime.TryOpenRecovery(Recovery(proof.CurrentGeneration, proof.CurrentSha256), _limits,
            secondOutbox, c => missingOutbox = c), Is.True);
        DrainUntil(missingOutboxRuntime, () => missingOutbox != null);
        Assert.That(missingOutbox.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(File.Exists(secondOutbox), Is.False, "recovery may not replace a missing outbox");
        Shutdown(missingOutboxRuntime);
    }

    [Test]
    public void PreviousCheckpointIsProofOnlyAndBlocksOnlyRecoveredGenerationWritesUntilAcknowledged()
    {
        string outboxPath = OutboxPath(); var createProvider = new Provider(); var create = Runtime(createProvider);
        ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null);
        ZoneLifecycleAuthorityRecord commit = Record(original.Current, 2, ZoneLifecycleAuthorityPhase.CommitIntent,
            new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 0, 0, -1));
        Persist(create, original, commit);
        ZoneLifecycleAuthorityCheckpointProof durable = original.CaptureCheckpointProof();
        Assert.That(durable.HasPrevious, Is.True); Assert.That(durable.PreviousGeneration, Is.EqualTo(1));
        Shutdown(create);

        var recoveryProvider = new Provider { Token = 8 }; var recovery = Runtime(recoveryProvider); ZoneLifecycleAuthorityHandle recovered = null;
        Assert.That(recovery.TryOpenRecovery(Recovery(durable.PreviousGeneration, durable.PreviousSha256), _limits,
            outboxPath, c => recovered = c.Authority), Is.True);
        DrainUntil(recovery, () => recovered != null);
        Assert.That(recovered.Current.Generation, Is.EqualTo(2), "previous proof must never select the old record");
        Assert.That(recovered.RecoveryCheckpointPending, Is.True);
        ZoneLifecycleAuthorityRecord active = Record(recovered.Current, 3, ZoneLifecycleAuthorityPhase.Active,
            new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 0, 0, -1));
        Assert.That(recovery.TryPersistLifecycleAuthority(_identity.PlacementId, active), Is.False);
        Assert.That(recovered.AcknowledgeRecoveryCheckpoint(2, new string('b', 64)), Is.False);
        Assert.That(recovered.AcknowledgeRecoveryCheckpoint(durable.CurrentGeneration, durable.CurrentSha256), Is.True);
        Persist(recovery, recovered, active);
        Assert.That(recovered.Current.Generation, Is.EqualTo(3));
        Shutdown(recovery);
    }

    [Test]
    public void RecoveredCurrentCheckpointAllowsOneWriteThenRequiresItsExactCheckpoint()
    {
        string outboxPath = OutboxPath(); var createProvider = new Provider(); var create = Runtime(createProvider);
        ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null);
        ZoneLifecycleOutboxSnapshot open = new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(),
            ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        Persist(create, original, Record(original.Current, 2, ZoneLifecycleAuthorityPhase.CommitIntent, open));
        Assert.That(original.RecoveryCheckpointPending, Is.False, "ordinary writes do not wait for a recovery checkpoint");
        ZoneLifecycleAuthorityCheckpointProof checkpoint = original.CaptureCheckpointProof();
        Shutdown(create);

        var recoveryProvider = new Provider { Token = 8 }; var recovery = Runtime(recoveryProvider);
        ZoneLifecycleAuthorityHandle recovered = null;
        Assert.That(recovery.TryOpenRecovery(Recovery(checkpoint.CurrentGeneration, checkpoint.CurrentSha256), _limits,
            outboxPath, c => recovered = c.Authority), Is.True);
        DrainUntil(recovery, () => recovered != null);
        Assert.That(recovered.RecoveryCheckpointPending, Is.False);

        Persist(recovery, recovered, Record(recovered.Current, 3, ZoneLifecycleAuthorityPhase.Active, open));
        Assert.That(recovered.RecoveryCheckpointPending, Is.True);
        ZoneLifecycleOutboxSnapshot ahead = new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(),
            ZoneLifecycleOutboxSealState.Open, 1, 0, -1);
        ZoneLifecycleAuthorityRecord next = Record(recovered.Current, 4, ZoneLifecycleAuthorityPhase.Active, ahead);
        Assert.That(recovery.TryPersistLifecycleAuthority(_identity.PlacementId, next), Is.False);

        ZoneLifecycleAuthorityCheckpointProof written = recovered.CaptureCheckpointProof();
        Assert.That(recovered.AcknowledgeRecoveryCheckpoint(written.CurrentGeneration, written.CurrentSha256), Is.True);
        Persist(recovery, recovered, next);
        Assert.That(recovered.Current.Generation, Is.EqualTo(4));
        Assert.That(recovered.RecoveryCheckpointPending, Is.True);
        Shutdown(recovery);
    }

    [Test]
    public void RecoveryCheckpointMismatchAndLeaseLossFailClosedWithoutChangingFiles()
    {
        string outboxPath = OutboxPath(); var createProvider = new Provider(); var create = Runtime(createProvider);
        ZoneLifecycleAuthorityHandle authority = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => authority = c.Authority), Is.True);
        DrainUntil(create, () => authority != null); ZoneLifecycleAuthorityCheckpointProof proof = authority.CaptureCheckpointProof(); Shutdown(create);
        byte[] beforeOutbox = File.ReadAllBytes(outboxPath), beforeSidecar = File.ReadAllBytes(SidecarPath());

        var mismatchProvider = new Provider { Token = 9 }; var mismatch = Runtime(mismatchProvider); ZonePlacementOutboxCompletion failed = null;
        Assert.That(mismatch.TryOpenRecovery(Recovery(proof.CurrentGeneration, new string('c', 64)), _limits, outboxPath, c => failed = c), Is.True);
        DrainUntil(mismatch, () => failed != null);
        Assert.That(failed.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(beforeOutbox));
        Assert.That(File.ReadAllBytes(SidecarPath()), Is.EqualTo(beforeSidecar));
        Shutdown(mismatch);
        File.Delete(outboxPath); File.Delete(SidecarPath());

        string fencedPath = OutboxPath();
        var fencedProvider = new Provider(); fencedProvider.LifecycleFaults = new LifecycleFence(3, fencedProvider);
        var fencedRuntime = Runtime(fencedProvider); ZonePlacementOutboxCompletion fenced = null;
        Assert.That(fencedRuntime.TryOpenAuthorized(Authorized(), _limits, fencedPath, c => fenced = c), Is.True);
        DrainUntil(fencedRuntime, () => fenced != null);
        Assert.That(fenced.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(fenced.Error, Is.TypeOf<ZoneLifecycleAuthorityPersistedButFencedException>());
        Assert.That(File.Exists(fencedPath), Is.False);
        Shutdown(fencedRuntime);
    }

    [Test]
    public void RecoveryRequiresExactOriginalFullC2BeyondPlacementIdentity()
    {
        string outboxPath = OutboxPath(); var createProvider = new Provider(); var create = Runtime(createProvider);
        ZoneLifecycleAuthorityHandle authority = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => authority = c.Authority), Is.True);
        DrainUntil(create, () => authority != null); ZoneLifecycleAuthorityCheckpointProof proof = authority.CaptureCheckpointProof(); Shutdown(create);
        byte[] before = File.ReadAllBytes(outboxPath);

        var substituted = new ZoneLifecycleFullC2(_c2.ProtocolVersion, _c2.SessionId, _c2.UserId, _c2.AuthSessionId,
            _c2.SessionEpoch, _c2.ConsumerEpoch + 1, Id(60), _c2.GatewayInstanceId, _c2.RoutingOwnerFencingToken + 1,
            _c2.PlacementId, _c2.ZoneId, _c2.ZoneName, _c2.ZoneGeneration, _c2.AdmissionAttemptId,
            _c2.AdmissionPurpose, _c2.TransferId);
        var request = new ZoneLifecycleRecoveryOpenRequest(substituted, _directory, 1,
            ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(1), proof.CurrentGeneration, proof.CurrentSha256);
        var recoveryProvider = new Provider { Token = 9 }; var recovery = Runtime(recoveryProvider); ZonePlacementOutboxCompletion result = null;
        Assert.That(recovery.TryOpenRecovery(request, _limits, outboxPath, c => result = c), Is.True);
        DrainUntil(recovery, () => result != null);
        Assert.That(result.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(result.Error, Is.TypeOf<ZoneLifecycleAuthorityOpenException>());
        Assert.That(((ZoneLifecycleAuthorityOpenException)result.Error).Result, Is.EqualTo(ZoneLifecycleAuthorityLoad.HardCorruption));
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(before));
        Shutdown(recovery);
    }

    [Test]
    public void RecoveryRejectsOutboxEffectsThatPredateDurableAuthority()
    {
        string outboxPath = OutboxPath(); var createProvider = new Provider(); var create = Runtime(createProvider);
        ZoneLifecycleAuthorityHandle authority = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => authority = c.Authority), Is.True);
        DrainUntil(create, () => authority != null);
        ZoneLifecycleAuthorityCheckpointProof checkpoint = authority.CaptureCheckpointProof();
        Shutdown(create);

        var mutationProvider = new Provider();
        using (ZoneDurableOutbox outbox = ZoneDurableOutbox.OpenExisting(outboxPath, _identity, _limits,
            mutationProvider.Acquire(_identity, ZoneOutboxOwnershipMode.Active)))
        {
            Assert.That(outbox.TryReserve(ZoneEventDraft.EnemyKilled("not-authorized"), DateTime.UtcNow,
                out ZoneOutboxReservation reservation), Is.True);
            outbox.CommitReserved(reservation, DateTime.UtcNow);
        }
        byte[] changedOutbox = File.ReadAllBytes(outboxPath);

        var recoveryProvider = new Provider { Token = 8 }; var recovery = Runtime(recoveryProvider);
        ZonePlacementOutboxCompletion result = null;
        Assert.That(recovery.TryOpenRecovery(Recovery(checkpoint.CurrentGeneration, checkpoint.CurrentSha256), _limits,
            outboxPath, c => result = c), Is.True);
        DrainUntil(recovery, () => result != null);
        Assert.That(result.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(result.Error, Is.TypeOf<InvalidDataException>());
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(changedOutbox));
        Shutdown(recovery);
    }

    [Test]
    public void RecoveryRejectsLostLeaseAndOutboxBehindDurableAuthorityWithoutMutation()
    {
        string outboxPath = OutboxPath(); var createProvider = new Provider(); var create = Runtime(createProvider);
        ZoneLifecycleAuthorityHandle authority = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => authority = c.Authority), Is.True);
        DrainUntil(create, () => authority != null);
        ZoneLifecycleOutboxSnapshot open = new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(),
            ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        Persist(create, authority, Record(authority.Current, 2, ZoneLifecycleAuthorityPhase.CommitIntent, open));
        Persist(create, authority, Record(authority.Current, 3, ZoneLifecycleAuthorityPhase.Active, open));
        ZoneLifecycleOutboxSnapshot ahead = new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(),
            ZoneLifecycleOutboxSealState.Open, 1, 0, -1);
        Persist(create, authority, Record(authority.Current, 4, ZoneLifecycleAuthorityPhase.Active, ahead));
        ZoneLifecycleAuthorityCheckpointProof checkpoint = authority.CaptureCheckpointProof();
        Shutdown(create);
        byte[] beforeOutbox = File.ReadAllBytes(outboxPath), beforeSidecar = File.ReadAllBytes(SidecarPath());

        var lostProvider = new Provider { Current = false, Token = 8 }; var lost = Runtime(lostProvider);
        ZonePlacementOutboxCompletion lostResult = null;
        Assert.That(lost.TryOpenRecovery(Recovery(checkpoint.CurrentGeneration, checkpoint.CurrentSha256), _limits,
            outboxPath, c => lostResult = c), Is.True);
        DrainUntil(lost, () => lostResult != null);
        Assert.That(lostResult.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Shutdown(lost);
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(beforeOutbox));
        Assert.That(File.ReadAllBytes(SidecarPath()), Is.EqualTo(beforeSidecar));

        var recoveryProvider = new Provider { Token = 9 }; var recovery = Runtime(recoveryProvider);
        ZonePlacementOutboxCompletion result = null;
        Assert.That(recovery.TryOpenRecovery(Recovery(checkpoint.CurrentGeneration, checkpoint.CurrentSha256), _limits,
            outboxPath, c => result = c), Is.True);
        DrainUntil(recovery, () => result != null);
        Assert.That(result.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(result.Error, Is.TypeOf<InvalidDataException>());
        Shutdown(recovery);
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(beforeOutbox));
        Assert.That(File.ReadAllBytes(SidecarPath()), Is.EqualTo(beforeSidecar));
    }

    [Test]
    public void RecoveryAcceptsSealPersistedAfterDurableDrainIntentWithoutRollingBackCurrent()
    {
        string outboxPath = OutboxPath(); var createProvider = new Provider(); var create = Runtime(createProvider);
        ZoneLifecycleAuthorityHandle authority = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => authority = c.Authority), Is.True);
        DrainUntil(create, () => authority != null);
        AdvanceToDrainIntent(create, authority);
        ZoneLifecycleAuthorityCheckpointProof checkpoint = authority.CaptureCheckpointProof();
        Assert.That(create.RequestSeal(_identity.PlacementId), Is.True);
        DrainUntil(create, () => create.GetState(_identity.PlacementId) == ZonePlacementOutboxState.CloseEligible);
        Shutdown(create);
        byte[] sealedOutbox = File.ReadAllBytes(outboxPath);

        var recoveryProvider = new Provider { Token = 8 }; var recovery = Runtime(recoveryProvider);
        ZoneLifecycleAuthorityHandle recovered = null;
        Assert.That(recovery.TryOpenRecovery(Recovery(checkpoint.CurrentGeneration, checkpoint.CurrentSha256), _limits,
            outboxPath, c => recovered = c.Authority), Is.True);
        DrainUntil(recovery, () => recovered != null);
        Assert.That(recovered.Current.Generation, Is.EqualTo(checkpoint.CurrentGeneration));
        Assert.That(recovered.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.DrainIntent));
        Assert.That(recovered.Current.Outbox.SealState, Is.EqualTo(ZoneLifecycleOutboxSealState.Open));
        Shutdown(recovery);
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(sealedOutbox));
    }

    [Test]
    public void BootstrapPersistsOneRecoveryIdentityAndRequiresExactClaimBeforeAnyFurtherEffect()
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null); Shutdown(create);
        byte[] durableOutbox = File.ReadAllBytes(outboxPath);

        int recoveryIds = 0; var provider = new Provider { Token = 8 }; var recovery = Runtime(provider);
        ZoneLifecycleAuthorityHandle opened = null;
        Assert.That(recovery.TryOpenRecoveryBootstrap(Bootstrap(() => { recoveryIds++; return Id(70); }), _limits,
            outboxPath, c => opened = c.Authority), Is.True);
        DrainUntil(recovery, () => opened != null);
        Assert.That(recoveryIds, Is.EqualTo(1));
        Assert.That(opened.Current.Generation, Is.EqualTo(2));
        Assert.That(opened.Current.Correlations.RecoveryId, Is.EqualTo(Id(70)));
        Assert.That(opened.RecoveryClaimPending, Is.True);
        Assert.That(opened.RecoveryCheckpointPending, Is.True);
        Assert.That(recovery.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out ZoneLifecycleRecoveryBootstrapOffer offer), Is.True);
        Assert.That(offer.Checkpoint.CurrentGeneration, Is.EqualTo(2));
        Assert.That(offer.Checkpoint.HasPrevious, Is.True);
        Assert.That(offer.Checkpoint.PreviousGeneration, Is.EqualTo(1));
        Assert.That(offer.RecoveryLease.Mode, Is.EqualTo(ZoneOutboxOwnershipMode.Recovery));
        Assert.That(offer.RecoveryLease.FencingToken, Is.EqualTo(8));
        Assert.That(offer.OriginalAuthorityKey, Is.EqualTo(ZoneLifecycleRecoveryOriginalAuthorityKey.Prefix + offer.OriginalAuthoritySha256));
        byte[] exposedCurrent = offer.Checkpoint.CurrentBytes, exposedPrevious = offer.Checkpoint.PreviousBytes;
        exposedCurrent[0] ^= 0xff; exposedPrevious[0] ^= 0xff;
        Assert.That(offer.Checkpoint.CurrentBytes, Is.Not.EqualTo(exposedCurrent));
        Assert.That(offer.Checkpoint.PreviousBytes, Is.Not.EqualTo(exposedPrevious));

        ZoneLifecycleAuthorityCheckpointProof authorityBeforeAck = opened.CaptureCheckpointProof();
        Assert.That(recovery.TryReadOldestPending(_identity.PlacementId), Is.False);
        Assert.That(recovery.TryReadOldestPendingForTransport(_identity.PlacementId), Is.False);
        Assert.That(recovery.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("blocked"), DateTime.UtcNow), Is.False);
        Assert.That(recovery.TryReserveOperationPermit(_identity.PlacementId, 16, out _), Is.False);
        Assert.That(recovery.TryBeginNormalCloseDrain(_identity.PlacementId), Is.False);
        Assert.That(recovery.RequestSeal(_identity.PlacementId), Is.False);
        Assert.That(opened.AcknowledgeRecoveryCheckpoint(offer.Checkpoint.CurrentGeneration, offer.Checkpoint.CurrentSha256), Is.False);
        var next = Record(opened.Current, 3, ZoneLifecycleAuthorityPhase.CommitIntent,
            new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 0, 0, -1));
        Assert.That(recovery.TryPersistLifecycleAuthority(_identity.PlacementId, next), Is.False);
        Assert.That(opened.CaptureCheckpointProof().CurrentBytes, Is.EqualTo(authorityBeforeAck.CurrentBytes));
        Assert.That(opened.CaptureCheckpointProof().CurrentSha256, Is.EqualTo(authorityBeforeAck.CurrentSha256));

        int[] preClaimMutations = { 1, 2, 3, 4, 5, 6, 9, 10, 11, 12, 13, 14, 15, 16 };
        foreach (int mutation in preClaimMutations)
        {
            Assert.That(Acknowledge(recovery, Claim(offer, mutation)),
                Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimRejected),
                "claim field mutation " + mutation + " was accepted");
            Assert.That(opened.RecoveryClaimPending, Is.True);
        }
        ZoneLifecycleRecoveryClaimAcknowledgement claim = Claim(offer);
        Assert.That(Acknowledge(recovery, claim), Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimAcknowledged));
        Assert.That(Acknowledge(recovery, Claim(offer)), Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimAcknowledged), "exact ACK replay must be stable");
        Assert.That(Acknowledge(recovery, Claim(offer, 7)), Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimRejected));
        Assert.That(Acknowledge(recovery, Claim(offer, 8)), Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimRejected));
        Assert.That(Acknowledge(recovery, Claim(offer, 17)), Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimRejected));
        Assert.That(opened.RecoveryClaimPending, Is.False);
        Assert.That(opened.RecoveryCheckpointPending, Is.False);
        ZoneLifecycleAuthorityCheckpointProof afterAck = opened.CaptureCheckpointProof();
        Assert.That(recovery.TrySubmitEvent(_identity.PlacementId,
            ZoneEventDraft.EnemyKilled("blocked-after-claim"), DateTime.UtcNow), Is.False);
        Assert.That(recovery.TryReserveOperationPermit(_identity.PlacementId, 16, out _), Is.False);
        Assert.That(opened.CaptureCheckpointProof().CurrentBytes, Is.EqualTo(afterAck.CurrentBytes),
            "a cleanup claim does not authorize ordinary gameplay before a recovery phase is persisted");
        Persist(recovery, opened, next);
        Assert.That(opened.RecoveryCheckpointPending, Is.True, "later recovery writes retain the ordinary checkpoint fence");
        Shutdown(recovery);
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(durableOutbox));
    }

    [Test]
    public void StorageOnlyBootstrapPrepareReturnsOpaqueCapabilityAndEnterBindsOneOwner()
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null); Shutdown(create);
        byte[] outboxBefore = File.ReadAllBytes(outboxPath);

        var provider = new Provider { Token = 8 }; var recovery = Runtime(provider);
        ZonePlacementOutboxCompletion preparedCompletion = null;
        Assert.That(recovery.TryPrepareRecoveryBootstrap(Prepare(), _limits, outboxPath,
            c => preparedCompletion = c), Is.True);
        DrainUntil(recovery, () => preparedCompletion != null);
        Assert.That(preparedCompletion.Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapPrepared));
        Assert.That(preparedCompletion.Authority, Is.Null, "storage preparation does not publish owner authority");
        ZoneLifecycleRecoveryBootstrapPrepared prepared = preparedCompletion.RecoveryBootstrapPrepared;
        Assert.That(prepared, Is.Not.Null);
        Assert.That(prepared.Kind, Is.EqualTo(ZoneLifecycleRecoveryBootstrapPreparedKind.Recoverable));
        Assert.That(prepared.Authority.RecoveryBootstrapPrepared, Is.True);
        Assert.That(prepared.Authority.RecoveryClaimPending, Is.False);
        Assert.That(recovery.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out _), Is.False);
        Assert.That(recovery.TryReadOldestPending(_identity.PlacementId), Is.False);
        Assert.That(recovery.TryReadOldestPendingForTransport(_identity.PlacementId), Is.False);
        Assert.That(recovery.TrySubmitEvent(_identity.PlacementId,
            ZoneEventDraft.EnemyKilled("prepared"), DateTime.UtcNow), Is.False);
        Assert.That(recovery.TryReserveOperationPermit(_identity.PlacementId, 16, out _), Is.False);
        Assert.That(recovery.TryBeginNormalCloseDrain(_identity.PlacementId), Is.False);
        Assert.That(recovery.RequestSeal(_identity.PlacementId), Is.False);
        Assert.That(recovery.RequestClose(_identity.PlacementId), Is.False);
        Assert.That(recovery.TryPrepareRecoveryBootstrap(Prepare(), _limits, outboxPath), Is.False,
            "a duplicate prepare may not acquire a second slot or lock");
        var other = new ZoneOutboxIdentity(Id(80), 1, "other", 1, Id(81));
        Assert.That(recovery.TryOpen(other, _limits, Path.Combine(_directory, "other.outbox"),
            ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.False,
            "the prepared placement retains the only A slot");

        int factoryCalls = 0;
        var wrongOwner = new ZoneLifecycleRecoveryBootstrapOwnerBinding(C2(consumerEpoch: 4),
            "recovery-gateway", 20, () => { factoryCalls++; return Id(70); });
        Assert.That(recovery.TryEnterRecoveryBootstrap(prepared, wrongOwner), Is.False);
        Assert.That(factoryCalls, Is.Zero);

        ZonePlacementOutboxCompletion entered = null;
        var exactOwner = Owner(() => { factoryCalls++; return Id(70); });
        Assert.That(recovery.TryEnterRecoveryBootstrap(prepared, exactOwner, c => entered = c), Is.True);
        Assert.That(recovery.TryEnterRecoveryBootstrap(prepared, exactOwner), Is.False,
            "an accepted owner binding is one-shot");
        DrainUntil(recovery, () => entered != null);
        Assert.That(entered.Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapEntered));
        Assert.That(entered.Authority, Is.SameAs(prepared.Authority));
        Assert.That(factoryCalls, Is.EqualTo(1));
        Assert.That(prepared.Authority.RecoveryBootstrapPrepared, Is.False);
        Assert.That(prepared.Authority.RecoveryClaimPending, Is.True);
        Assert.That(recovery.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId,
            out ZoneLifecycleRecoveryBootstrapOffer offer), Is.True);
        Assert.That(offer.RecoveryId, Is.EqualTo(Id(70)));
        Shutdown(recovery);
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(outboxBefore));
    }

    [Test]
    public void PreparedBootstrapRejectsWorkerLeaseSwapAndRetainsItsBoundedObligation()
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null); Shutdown(create);
        byte[] sidecarBefore = File.ReadAllBytes(SidecarPath()), outboxBefore = File.ReadAllBytes(outboxPath);

        var provider = new Provider { Token = 8 }; var recovery = Runtime(provider);
        ZonePlacementOutboxCompletion preparedCompletion = null;
        Assert.That(recovery.TryPrepareRecoveryBootstrap(Prepare(), _limits, outboxPath,
            c => preparedCompletion = c), Is.True);
        DrainUntil(recovery, () => preparedCompletion != null);
        ZoneLifecycleRecoveryBootstrapPrepared prepared = preparedCompletion.RecoveryBootstrapPrepared;
        provider.BeforeRefresh = minimum =>
        {
            if (minimum == ZoneLifecycleAuthorityHandle.RecoveryBootstrapMinimumLeaseRemaining)
            {
                provider.BeforeRefresh = null;
                provider.HolderId = "replacement-holder";
            }
        };

        int factoryCalls = 0; ZonePlacementOutboxCompletion rejected = null;
        Assert.That(recovery.TryEnterRecoveryBootstrap(prepared,
            Owner(() => { factoryCalls++; return Id(70); }), c => rejected = c), Is.True);
        DrainUntil(recovery, () => rejected != null);
        Assert.That(rejected.Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapEnterRejected));
        Assert.That(rejected.RecoveryBootstrapPrepared, Is.SameAs(prepared));
        Assert.That(factoryCalls, Is.Zero, "a changed lease is rejected before RecoveryId generation");
        Assert.That(prepared.Authority.RecoveryBootstrapPrepared, Is.True);
        Assert.That(recovery.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Draining));
        Assert.That(recovery.TryEnterRecoveryBootstrap(prepared, Owner(() => Id(71))), Is.False);
        Assert.That(recovery.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out _), Is.False);
        Assert.That(recovery.TrySubmitEvent(_identity.PlacementId,
            ZoneEventDraft.EnemyKilled("stale-enter"), DateTime.UtcNow), Is.False);
        var other = new ZoneOutboxIdentity(Id(80), 1, "other", 1, Id(81));
        Assert.That(recovery.TryOpen(other, _limits, Path.Combine(_directory, "other.outbox"),
            ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.False);
        Shutdown(recovery);
        Assert.That(File.ReadAllBytes(SidecarPath()), Is.EqualTo(sidecarBefore));
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(outboxBefore));
    }

    [TestCase(1, false)]
    [TestCase(3, true)]
    public void AcceptedPreparedEnterFaultRetainsAuthorityAndCannotBecomeOrdinaryRetry(int boundary,
        bool recoveryIdentityDurable)
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null); Shutdown(create);
        byte[] sidecarBefore = File.ReadAllBytes(SidecarPath()), outboxBefore = File.ReadAllBytes(outboxPath);

        var provider = new Provider { Token = 8, LifecycleFaults = new LifecycleCrash(boundary) };
        var recovery = Runtime(provider); ZonePlacementOutboxCompletion preparedCompletion = null;
        Assert.That(recovery.TryPrepareRecoveryBootstrap(Prepare(), _limits, outboxPath,
            c => preparedCompletion = c), Is.True);
        DrainUntil(recovery, () => preparedCompletion != null);
        ZoneLifecycleRecoveryBootstrapPrepared prepared = preparedCompletion.RecoveryBootstrapPrepared;
        int factoryCalls = 0; ZonePlacementOutboxCompletion rejected = null;
        Assert.That(recovery.TryEnterRecoveryBootstrap(prepared,
            Owner(() => { factoryCalls++; return Id(70); }), c => rejected = c), Is.True);
        DrainUntil(recovery, () => rejected != null);
        Assert.That(rejected.Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapEnterRejected));
        Assert.That(factoryCalls, Is.EqualTo(1));
        Assert.That(recovery.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Draining));
        Assert.That(prepared.Authority.RecoveryBootstrapPrepared, Is.True);
        Assert.That(recovery.TryEnterRecoveryBootstrap(prepared, Owner(() => Id(71))), Is.False);
        Assert.That(recovery.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out _), Is.False);
        Assert.That(recovery.TryReadOldestPending(_identity.PlacementId), Is.False);
        Assert.That(recovery.TryReserveOperationPermit(_identity.PlacementId, 16, out _), Is.False);
        Shutdown(recovery);
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(outboxBefore));
        if (recoveryIdentityDurable)
            Assert.That(File.ReadAllBytes(SidecarPath()), Is.Not.EqualTo(sidecarBefore));
        else
            Assert.That(File.ReadAllBytes(SidecarPath()), Is.EqualTo(sidecarBefore));
    }

    [Test]
    public void ConfirmedWithoutRecoveryIdentityPreparesOnlyBoundedTerminalCleanup()
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle authority = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => authority = c.Authority), Is.True);
        DrainUntil(create, () => authority != null);
        AdvanceToConfirmed(create, authority, false);
        ZoneLifecycleAuthorityCheckpointProof confirmed = authority.CaptureCheckpointProof();
        Shutdown(create);

        int factoryCalls = 0; var recovery = Runtime(new Provider { Token = 8 });
        ZonePlacementOutboxCompletion completion = null;
        Assert.That(recovery.TryPrepareRecoveryBootstrap(Prepare(), _limits, outboxPath,
            c => completion = c), Is.True);
        DrainUntil(recovery, () => completion != null);
        Assert.That(completion.Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapPrepared));
        Assert.That(completion.Authority, Is.Null);
        ZoneLifecycleRecoveryBootstrapPrepared prepared = completion.RecoveryBootstrapPrepared;
        Assert.That(prepared.Kind, Is.EqualTo(ZoneLifecycleRecoveryBootstrapPreparedKind.TerminalCleanup));
        Assert.That(prepared.Authority.RecoveryBootstrapTerminal, Is.True);
        Assert.That(prepared.Authority.CaptureCheckpointProof().CurrentBytes, Is.EqualTo(confirmed.CurrentBytes));
        Assert.That(recovery.TryEnterRecoveryBootstrap(prepared,
            Owner(() => { factoryCalls++; return Id(70); })), Is.False);
        Assert.That(factoryCalls, Is.Zero);
        Assert.That(recovery.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out _), Is.False);
        Assert.That(recovery.TrySubmitEvent(_identity.PlacementId,
            ZoneEventDraft.EnemyKilled("terminal"), DateTime.UtcNow), Is.False);
        var other = new ZoneOutboxIdentity(Id(80), 1, "other", 1, Id(81));
        Assert.That(recovery.TryOpen(other, _limits, Path.Combine(_directory, "other.outbox"),
            ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.False);
        Shutdown(recovery);
    }

    [TestCase("authority-corrupt")]
    [TestCase("outbox-ahead")]
    [TestCase("outbox-swap")]
    [TestCase("c2-field")]
    public void StorageOnlyPrepareRejectsCorruptionSwapAndOriginalMismatchWithoutPublishingCapability(string mutation)
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle authority = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => authority = c.Authority), Is.True);
        DrainUntil(create, () => authority != null); Shutdown(create);

        ZoneLifecycleRecoveryBootstrapPrepareRequest request = Prepare();
        if (mutation == "authority-corrupt")
        {
            File.WriteAllBytes(SidecarPath(), new byte[] { 0x43, 0x31, 0x00 });
        }
        else if (mutation == "outbox-ahead")
        {
            var mutationProvider = new Provider();
            using (ZoneDurableOutbox outbox = ZoneDurableOutbox.OpenExisting(outboxPath, _identity, _limits,
                mutationProvider.Acquire(_identity, ZoneOutboxOwnershipMode.Active)))
            {
                Assert.That(outbox.TryReserve(ZoneEventDraft.EnemyKilled("unauthorized-before-prepare"),
                    DateTime.UtcNow, out ZoneOutboxReservation reservation), Is.True);
                outbox.CommitReserved(reservation, DateTime.UtcNow);
            }
        }
        else if (mutation == "outbox-swap")
        {
            var other = new ZoneOutboxIdentity(Id(80), 1, "other", 1, Id(81));
            string otherPath = Path.Combine(_directory, "other.outbox");
            var mutationProvider = new Provider();
            using (ZoneDurableOutbox outbox = ZoneDurableOutbox.CreateNew(otherPath, other, _limits,
                mutationProvider.Acquire(other, ZoneOutboxOwnershipMode.Active))) { }
            File.WriteAllBytes(outboxPath, File.ReadAllBytes(otherPath));
        }
        else
        {
            request = new ZoneLifecycleRecoveryBootstrapPrepareRequest(C2(consumerEpoch: 4), _directory, 1,
                ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(1));
        }
        byte[] sidecarBefore = File.ReadAllBytes(SidecarPath()), outboxBefore = File.ReadAllBytes(outboxPath);

        var recovery = Runtime(new Provider { Token = 8 }); ZonePlacementOutboxCompletion failed = null;
        Assert.That(recovery.TryPrepareRecoveryBootstrap(request, _limits, outboxPath, c => failed = c), Is.True);
        DrainUntil(recovery, () => failed != null);
        Assert.That(failed.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(failed.Authority, Is.Null);
        Assert.That(failed.RecoveryBootstrapPrepared, Is.Null);
        Assert.That(recovery.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed));
        Shutdown(recovery);
        Assert.That(File.ReadAllBytes(SidecarPath()), Is.EqualTo(sidecarBefore));
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(outboxBefore));
    }

    [Test]
    public void TypedCreateUsesOneFrozenRequestAndExactDuplicateResult()
    {
        TypedRecovery recovery = OpenTypedRecovery();
        Assert.That(recovery.Runtime.TryCaptureRecoveryRequestDraft(_identity.PlacementId,
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer, recovery.Capability,
            out ZoneLifecycleRecoveryRequestDraft draft), Is.True);
        Assert.That(recovery.Runtime.TryCaptureRecoveryRequestDraft(_identity.PlacementId,
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer, recovery.Capability,
            out ZoneLifecycleRecoveryRequestDraft duplicateDraft), Is.True);
        Assert.That(duplicateDraft, Is.SameAs(draft));
        ZoneLifecycleRecoveryRequestSnapshot request = BindRequest(recovery.Runtime, draft);
        Assert.That(recovery.Runtime.TryBindRecoveryRequest(_identity.PlacementId, draft,
            request.RequestSha256, out ZoneLifecycleRecoveryRequestSnapshot duplicate), Is.True);
        Assert.That(duplicate, Is.SameAs(request));
        LifecycleRecoveryWireBody changedPacket = RequestPacket(draft);
        changedPacket.ProofRevision++;
        Assert.That(LifecycleRecoveryWireRequestDigest.TryCompute(changedPacket,
            RequestWireKind(draft.Kind), ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes,
            out string changedDigest), Is.True);
        Assert.That(changedDigest, Is.Not.EqualTo(request.RequestSha256),
            "a changed concrete packet cannot pass the sender or receiver digest check");
        Assert.That(recovery.Runtime.TryBindRecoveryRequest(_identity.PlacementId, draft,
            Hash('f'), out _), Is.False, "a conflicting digest cannot replace the retained packet");
        byte[] mutable = request.Checkpoint.CurrentBytes; mutable[0] ^= 0xff;
        Assert.That(request.Checkpoint.CurrentBytes[0], Is.Not.EqualTo(mutable[0]));

        ZoneLifecycleRecoveryClaimAcknowledgement claim = Claim(recovery.Offer, request,
            recovery.Registration, 1, 1);
        var acknowledgement = Ack(ZoneLifecycleRecoveryClaimAckKind.Create, request,
            recovery.Capability, recovery.Registration, 1, null, claim);
        Assert.That(ApplyTyped(recovery.Runtime, acknowledgement).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied));
        Assert.That(ApplyTyped(recovery.Runtime, acknowledgement).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied),
            "the bounded last result makes an exact duplicate stable");
        Assert.That(recovery.Authority.RecoveryClaim.EqualsExact(claim), Is.True);
        Assert.That(recovery.Authority.RecoveryClaimPending, Is.False);

        var foreignIssuer = new ZoneLifecycleRecoveryRegistrationIssuer(new object());
        Assert.That(recovery.Runtime.TryCaptureRecoveryRequestDraft(_identity.PlacementId,
            ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer, foreignIssuer.Replace(), out _), Is.False);
        var other = new ZoneOutboxIdentity(Id(80), 1, "other", 1, Id(81));
        Assert.That(recovery.Runtime.TryOpen(other, _limits, Path.Combine(_directory, "other.outbox"),
            ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.False,
            "the unresolved recovery retains the one placement slot");
        Shutdown(recovery.Runtime);
    }

    [Test]
    public void ClosedRecoveryHandleDoesNotExposeIssuerBeforePlacementRemoval()
    {
        TypedRecovery recovery = OpenTypedRecovery();
        try
        {
            Assert.That(recovery.Runtime.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Draining));
            Assert.That(recovery.Runtime.TryGetRecoveryRegistrationIssuer(_identity.PlacementId, out _), Is.True);
            // Reproduce completion's window: the worker has closed the handle but has not removed its placement.
            recovery.Authority.CloseAttached();
            Assert.That(recovery.Runtime.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Draining));
            Assert.That(recovery.Runtime.TryGetRecoveryRegistrationIssuer(_identity.PlacementId, out var issuer), Is.False);
            Assert.That(issuer, Is.Null);
            Assert.That(recovery.Authority.TryGetRecoveryRegistrationIssuer(out _), Is.False);
        }
        finally { Shutdown(recovery.Runtime); }
    }

    [Test]
    public void TypedInitialBindingRevokedDuringWorkerRetainsPreparedWithoutMintingRecoveryIdentity()
    {
        string outboxPath = OutboxPath();
        var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath,
            completion => original = completion.Authority), Is.True);
        DrainUntil(create, () => original != null); Shutdown(create);

        var provider = new Provider { Token = 8 };
        var runtime = Runtime(provider); ZonePlacementOutboxCompletion preparedCompletion = null;
        Assert.That(runtime.TryPrepareRecoveryBootstrap(Prepare(), _limits, outboxPath,
            completion => preparedCompletion = completion), Is.True);
        DrainUntil(runtime, () => preparedCompletion != null);
        ZoneLifecycleRecoveryBootstrapPrepared prepared = preparedCompletion.RecoveryBootstrapPrepared;
        ZoneLifecycleRecoveryRequestSnapshot hello = CaptureHello(runtime);
        Assert.That(runtime.TryGetRecoveryRegistrationIssuer(_identity.PlacementId,
            out ZoneLifecycleRecoveryRegistrationIssuer issuer), Is.True);
        ZoneLifecycleRecoveryRegistrationIssuer.Capability capability = issuer.Replace();
        ZoneLifecycleRecoveryRegistrationEcho registration = Registration("recovery-gateway", 20, 9);
        int factoryCalls = 0;
        var binding = new ZoneLifecycleRecoveryInitialOwnerBinding(hello,
            Owner(() => { factoryCalls++; return Id(70); }), capability, registration, 1);
        runtime.EditorBeforeTypedRecoveryBootstrapEnterForTests = () =>
        {
            runtime.EditorBeforeTypedRecoveryBootstrapEnterForTests = null;
            Assert.That(issuer.Revoke(capability), Is.True);
        };

        ZonePlacementOutboxCompletion rejected = null;
        Assert.That(runtime.TryEnterRecoveryBootstrap(prepared, binding,
            completion => rejected = completion), Is.True);
        DrainUntil(runtime, () => rejected != null);
        Assert.That(rejected.Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapEnterRejected));
        Assert.That(factoryCalls, Is.Zero);
        Assert.That(prepared.Authority.RecoveryBootstrapPrepared, Is.True);
        Assert.That(prepared.Authority.RecoveryClaimPending, Is.False);
        Assert.That(runtime.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out _), Is.False);

        ZoneLifecycleRecoveryRegistrationIssuer.Capability successor = issuer.Replace();
        ZoneLifecycleRecoveryRegistrationEcho successorRegistration =
            Registration("recovery-gateway", 20, 10);
        var successorBinding = new ZoneLifecycleRecoveryInitialOwnerBinding(hello,
            Owner(() => { factoryCalls++; return Id(70); }), successor, successorRegistration, 1);
        ZonePlacementOutboxCompletion entered = null;
        Assert.That(runtime.TryEnterRecoveryBootstrap(prepared, successorBinding,
            completion => entered = completion), Is.True);
        DrainUntil(runtime, () => entered != null);
        Assert.That(entered.Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapEntered));
        Assert.That(factoryCalls, Is.EqualTo(1));
        Assert.That(prepared.Authority.RecoveryClaimPending, Is.True);
        Assert.That(runtime.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out _), Is.True);
        var other = new ZoneOutboxIdentity(Id(80), 1, "other", 1, Id(81));
        Assert.That(runtime.TryOpen(other, _limits, Path.Combine(_directory, "other.outbox"),
            ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.False,
            "the retry reuses the retained recovery charge instead of opening another A slot");
        Shutdown(runtime);
    }

    [Test]
    public void UnboundDraftCannotBindAfterRegistrationReplacementAndCurrentDraftCanBind()
    {
        TypedRecovery recovery = OpenTypedRecovery();
        Assert.That(recovery.Runtime.TryCaptureRecoveryRequestDraft(_identity.PlacementId,
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer, recovery.Capability,
            out ZoneLifecycleRecoveryRequestDraft staleDraft), Is.True);
        LifecycleRecoveryWireBody stalePacket = RequestPacket(staleDraft);
        Assert.That(LifecycleRecoveryWireRequestDigest.TryCompute(stalePacket,
            LifecycleRecoveryWirePacketKind.RecoveryOffer,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string staleDigest), Is.True);

        ZoneLifecycleRecoveryRegistrationIssuer.Capability successor = recovery.Issuer.Replace();
        Assert.That(recovery.Runtime.TryBindRecoveryRequest(_identity.PlacementId, staleDraft,
            staleDigest, out _), Is.False, "a disconnected registration cannot make its draft sendable");
        Assert.That(recovery.Runtime.TryCaptureRecoveryRequestDraft(_identity.PlacementId,
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer, successor,
            out ZoneLifecycleRecoveryRequestDraft currentDraft), Is.True);
        Assert.That(currentDraft, Is.Not.SameAs(staleDraft));
        ZoneLifecycleRecoveryRequestSnapshot current = BindRequest(recovery.Runtime, currentDraft);
        Assert.That(current.RequestCapability, Is.SameAs(successor));
        Shutdown(recovery.Runtime);
    }

    [Test]
    public void TypedAckRejectsOldProofForeignRuntimeAndChangedBoundRegistration()
    {
        TypedRecovery recovery = OpenTypedRecovery();
        ZoneLifecycleRecoveryRequestSnapshot oldRequest = CaptureRequest(recovery,
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer);
        ZoneLifecycleRecoveryClaimAcknowledgement oldClaim = Claim(recovery.Offer, oldRequest,
            recovery.Registration, 1, 1);
        var oldAcknowledgement = Ack(ZoneLifecycleRecoveryClaimAckKind.Create, oldRequest,
            recovery.Capability, recovery.Registration, 1, null, oldClaim);

        recovery.Provider.ExpiresUtc = recovery.Provider.ExpiresUtc.AddMinutes(1);
        ZonePlacementOutboxCompletion refreshed = null;
        Assert.That(recovery.Runtime.TryRefreshRecoveryBootstrapOffer(_identity.PlacementId,
            completion => refreshed = completion), Is.True);
        DrainUntil(recovery.Runtime, () => refreshed != null);
        Assert.That(refreshed.Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapOfferRefreshed));
        Assert.That(recovery.Runtime.TryBindRecoveryRequest(_identity.PlacementId, oldRequest.Draft,
            oldRequest.RequestSha256, out _), Is.False, "proof refresh invalidates the old draft and snapshot");
        Assert.That(recovery.Runtime.TryApplyRecoveryClaimAck(_identity.PlacementId,
            oldAcknowledgement), Is.False, "an old frozen proof cannot reach the worker");

        var foreignRuntime = Runtime(new Provider { Token = 9 });
        Assert.That(foreignRuntime.TryApplyRecoveryClaimAck(_identity.PlacementId,
            oldAcknowledgement), Is.False, "a capability is scoped to its issuing runtime placement");
        Shutdown(foreignRuntime);

        Assert.That(recovery.Runtime.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId,
            out ZoneLifecycleRecoveryBootstrapOffer freshOffer), Is.True);
        ZoneLifecycleRecoveryRequestSnapshot freshRequest = CaptureRequest(recovery,
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer);
        ZoneLifecycleRecoveryClaimAcknowledgement freshClaim = Claim(freshOffer, freshRequest,
            recovery.Registration, 1, 1);
        var accepted = Ack(ZoneLifecycleRecoveryClaimAckKind.Create, freshRequest,
            recovery.Capability, recovery.Registration, 1, null, freshClaim);
        Assert.That(ApplyTyped(recovery.Runtime, accepted).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied));

        ZoneLifecycleRecoveryRegistrationEcho changedRegistration =
            Registration("recovery-gateway", 20, 10);
        var changed = Ack(ZoneLifecycleRecoveryClaimAckKind.Create, freshRequest,
            recovery.Capability, changedRegistration, 1, null, freshClaim);
        Assert.That(recovery.Runtime.TryApplyRecoveryClaimAck(_identity.PlacementId, changed), Is.False,
            "one changed field cannot replace the tuple already bound to this capability");
        Assert.That(recovery.Authority.RecoveryClaim.EqualsExact(freshClaim), Is.True);
        Shutdown(recovery.Runtime);
    }

    [Test]
    public void PreClaimRebindAndLocatedAdoptOnlyAClaimPendingPlacement()
    {
        TypedRecovery recovery = OpenTypedRecovery();
        ZoneLifecycleRecoveryRegistrationIssuer.Capability successor = recovery.Issuer.Replace();
        ZoneLifecycleRecoveryRegistrationEcho successorRegistration = Registration("successor", 30, 2);
        ZoneLifecycleRecoveryRequestSnapshot request = CaptureRequest(recovery,
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer, successor);
        var rebind = Ack(ZoneLifecycleRecoveryClaimAckKind.PreClaimRebind, request, successor,
            successorRegistration, 2, null, null);
        Assert.That(ApplyTyped(recovery.Runtime, rebind).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied));
        Assert.That(recovery.Authority.RecoveryClaim, Is.Null);
        Assert.That(recovery.Authority.RecoveryClaimPending, Is.True);

        ZoneLifecycleRecoveryRequestSnapshot reboundRequest = CaptureRequest(recovery,
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer, successor);
        ZoneLifecycleRecoveryClaimAcknowledgement created = Claim(recovery.Offer, reboundRequest,
            successorRegistration, 1, 1);
        Assert.That(ApplyTyped(recovery.Runtime, Ack(ZoneLifecycleRecoveryClaimAckKind.Create,
            reboundRequest, successor, successorRegistration, 2, null, created)).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied));
        Shutdown(recovery.Runtime);
    }

    [Test]
    public void LocatedClaimAckAdoptsOnlyAClaimPendingPlacement()
    {
        TypedRecovery locatedRecovery = OpenTypedRecovery();
        ZoneLifecycleRecoveryRegistrationIssuer.Capability locatedCapability = locatedRecovery.Issuer.Replace();
        ZoneLifecycleRecoveryRegistrationEcho locatedRegistration = Registration("located", 31, 3);
        ZoneLifecycleRecoveryRequestSnapshot locatedRequest = CaptureRequest(locatedRecovery,
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer, locatedCapability);
        ZoneLifecycleRecoveryClaimAcknowledgement locatedClaim = Claim(locatedRecovery.Offer,
            locatedRequest, locatedRegistration, 7, 9);
        Assert.That(ApplyTyped(locatedRecovery.Runtime, Ack(ZoneLifecycleRecoveryClaimAckKind.Located,
            locatedRequest, locatedCapability, locatedRegistration, 2, null, locatedClaim)).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied));
        Assert.That(locatedRecovery.Authority.RecoveryClaim.EqualsExact(locatedClaim), Is.True);
        Shutdown(locatedRecovery.Runtime);
    }

    [Test]
    public void KnownClaimRebindTakeoverCatchupAndCheckpointKeepExactPreviousEvidence()
    {
        TypedRecovery recovery = OpenTypedRecovery();
        ZoneLifecycleRecoveryClaimAcknowledgement initial = ApplyCreate(recovery);

        ZoneLifecycleRecoveryRegistrationIssuer.Capability sameOwnerCapability = recovery.Issuer.Replace();
        ZoneLifecycleRecoveryRegistrationEcho sameOwnerRegistration = Registration("recovery-gateway", 20, 4);
        ZoneLifecycleRecoveryRequestSnapshot sameOwnerRequest = CaptureRequest(recovery,
            ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer, sameOwnerCapability);
        Assert.That(ApplyTyped(recovery.Runtime, Ack(ZoneLifecycleRecoveryClaimAckKind.ClaimedSameOwnerRebind,
            sameOwnerRequest, sameOwnerCapability, sameOwnerRegistration, 1, initial, initial)).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied));
        Assert.That(recovery.Authority.RecoveryClaim.EqualsExact(initial), Is.True);

        ZoneLifecycleRecoveryRegistrationIssuer.Capability takeoverCapability = recovery.Issuer.Replace();
        ZoneLifecycleRecoveryRegistrationEcho takeoverRegistration = Registration("takeover", 30, 5);
        ZoneLifecycleRecoveryRequestSnapshot takeoverRequest = CaptureRequest(recovery,
            ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer, takeoverCapability);
        ZoneLifecycleRecoveryClaimAcknowledgement takeoverClaim = Claim(recovery.Offer, takeoverRequest,
            takeoverRegistration, 2, 2);
        Assert.That(ApplyTyped(recovery.Runtime, Ack(ZoneLifecycleRecoveryClaimAckKind.Takeover,
            takeoverRequest, takeoverCapability, takeoverRegistration, 2, initial, takeoverClaim)).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied));
        Assert.That(recovery.Authority.RecoveryClaim.EqualsExact(takeoverClaim), Is.True);
        Shutdown(recovery.Runtime);
    }

    [Test]
    public void LocatedKnownCatchupAndCheckpointKeepExactPreviousEvidence()
    {
        TypedRecovery catchup = OpenTypedRecovery();
        ZoneLifecycleRecoveryClaimAcknowledgement local = ApplyCreate(catchup);
        ZoneLifecycleRecoveryRegistrationIssuer.Capability catchupCapability = catchup.Issuer.Replace();
        ZoneLifecycleRecoveryRegistrationEcho catchupRegistration = Registration("catchup", 40, 6);
        ZoneLifecycleRecoveryRequestSnapshot catchupRequest = CaptureRequest(catchup,
            ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer, catchupCapability);
        ZoneLifecycleRecoveryClaimAcknowledgement caughtUp = Claim(catchup.Offer, catchupRequest,
            catchupRegistration, 4, 5);
        Assert.That(catchup.Runtime.TryApplyRecoveryClaimAck(_identity.PlacementId,
            Ack(ZoneLifecycleRecoveryClaimAckKind.Takeover, catchupRequest, catchupCapability,
                catchupRegistration, 2, local, caughtUp)), Is.False,
            "the +1 Takeover shape cannot silently accept a skipped database claim");
        Assert.That(ApplyTyped(catchup.Runtime, Ack(ZoneLifecycleRecoveryClaimAckKind.LocatedKnown,
            catchupRequest, catchupCapability, catchupRegistration, 2, local, caughtUp)).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied));

        ZoneLifecycleAuthorityRecord current = catchup.Authority.Current;
        var open = new ZoneLifecycleOutboxSnapshot(current.OriginalC2.PlacementIdentity(),
            ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        Persist(catchup.Runtime, catchup.Authority,
            Record(current, current.Generation + 1, ZoneLifecycleAuthorityPhase.CommitIntent, open));
        ZoneLifecycleRecoveryRegistrationIssuer.Capability checkpointCapability = catchup.Issuer.Replace();
        ZoneLifecycleRecoveryRegistrationEcho checkpointRegistration = Registration("catchup", 40, 7);
        ZoneLifecycleRecoveryRequestSnapshot checkpointRequest = CaptureRequest(catchup,
            ZoneLifecycleRecoveryRequestKind.CheckpointRequest, checkpointCapability);
        ZoneLifecycleRecoveryClaimAcknowledgement checkpointClaim = Claim(catchup.Offer, checkpointRequest,
            checkpointRegistration, caughtUp.RecoveryEpoch, caughtUp.ClaimVersion + 1);
        Assert.That(ApplyTyped(catchup.Runtime, Ack(ZoneLifecycleRecoveryClaimAckKind.Checkpoint,
            checkpointRequest, checkpointCapability, checkpointRegistration, 2, caughtUp, checkpointClaim)).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied));
        Assert.That(catchup.Authority.RecoveryCheckpointPending, Is.False);
        Shutdown(catchup.Runtime);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void WorkerFenceChangeCannotApplyAndExactCurrentRetryRecovers(bool replaceLeaseProof)
    {
        TypedRecovery recovery = OpenTypedRecovery();
        ZoneLifecycleRecoveryRequestSnapshot request = CaptureRequest(recovery,
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer);
        ZoneLifecycleRecoveryClaimAcknowledgement claim = Claim(recovery.Offer, request,
            recovery.Registration, 1, 1);
        var stale = Ack(ZoneLifecycleRecoveryClaimAckKind.Create, request, recovery.Capability,
            recovery.Registration, 1, null, claim);
        bool revoked = false;
        recovery.Runtime.EditorBeforeTypedRecoveryClaimApplyForTests = () =>
        {
            recovery.Runtime.EditorBeforeTypedRecoveryClaimApplyForTests = null;
            if (replaceLeaseProof) recovery.Provider.HolderId = "replacement-holder";
            else revoked = recovery.Issuer.Revoke(recovery.Capability);
        };
        Assert.That(ApplyTyped(recovery.Runtime, stale).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimRejected));
        Assert.That(revoked, Is.EqualTo(!replaceLeaseProof));
        Assert.That(recovery.Authority.RecoveryClaim, Is.Null);
        Assert.That(recovery.Authority.RecoveryClaimPending, Is.True);
        Assert.That(recovery.Runtime.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Draining));

        if (replaceLeaseProof) recovery.Provider.HolderId = IdN(89);
        ZoneLifecycleRecoveryRegistrationIssuer.Capability current = replaceLeaseProof ?
            recovery.Capability : recovery.Issuer.Replace();
        ZoneLifecycleRecoveryRegistrationEcho rebound = replaceLeaseProof ? recovery.Registration :
            Registration("recovery-gateway", 20, 8);
        ZoneLifecycleRecoveryRequestSnapshot retryRequest = replaceLeaseProof ? request :
            CaptureRequest(recovery, ZoneLifecycleRecoveryRequestKind.RecoveryOffer, current);
        var exactRetry = Ack(ZoneLifecycleRecoveryClaimAckKind.Create, retryRequest, current, rebound, 1, null,
            Claim(recovery.Offer, retryRequest, rebound, 1, 1));
        Assert.That(ApplyTyped(recovery.Runtime, exactRetry).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied));
        Assert.That(recovery.Authority.RecoveryClaimPending, Is.False);
        Shutdown(recovery.Runtime);
    }

    [Test]
    public void RecoveryOriginalAuthorityKeyMatchesBackendGoldenVectorAndBindsEveryFullC2Field()
    {
        const string expected = "3dbdaf071898b89a830deefa2e9cea98d67b4b1e8b6dc531aa4a72bb204b29a0";
        Assert.That(ZoneLifecycleRecoveryOriginalAuthorityKey.ComputeSha256(_c2), Is.EqualTo(expected));
        Assert.That(ZoneLifecycleRecoveryOriginalAuthorityKey.Compute(_c2),
            Is.EqualTo("lifecycle-recovery-original-v1:" + expected));

        var changed = new[]
        {
            C2(sessionId: "session-2"), C2(userId: "user-2"), C2(authSessionId: Id(11)),
            C2(sessionEpoch: 12), C2(consumerEpoch: 13), C2(consumerClaimId: Id(12)),
            C2(gatewayInstanceId: "gateway-2"), C2(routingOwnerFencingToken: 14), C2(placementId: Id(13)),
            C2(zoneId: Id(14)), C2(zoneName: "zone-2"), C2(zoneGeneration: 15),
            C2(admissionAttemptId: Id(15)), C2(admissionPurpose: "Transfer", transferId: Id(16))
        };
        foreach (ZoneLifecycleFullC2 value in changed)
            Assert.That(ZoneLifecycleRecoveryOriginalAuthorityKey.ComputeSha256(value), Is.Not.EqualTo(expected));
        ZoneLifecycleFullC2 transferA = C2(admissionPurpose: "Transfer", transferId: Id(16));
        ZoneLifecycleFullC2 transferB = C2(admissionPurpose: "Transfer", transferId: Id(17));
        Assert.That(ZoneLifecycleRecoveryOriginalAuthorityKey.ComputeSha256(transferA),
            Is.Not.EqualTo(ZoneLifecycleRecoveryOriginalAuthorityKey.ComputeSha256(transferB)));
        Assert.That(_c2.TransferId, Is.Empty, "the golden vector binds the Initial empty TransferId");

        ZoneLifecycleFullC2 utf8 = C2(userId: new string('界', 42));
        Assert.That(ZoneLifecycleRecoveryOriginalAuthorityKey.ComputeSha256(utf8), Has.Length.EqualTo(64));
        Assert.Throws<ArgumentException>(() => C2(userId: new string('界', 43)));
        Assert.Throws<ArgumentException>(() => C2(userId: "bad\ud800"));
    }

    [Test]
    public void BootstrapCurrentRecoveryGatewayUsesTheExistingStrict512ByteOwnerBoundary()
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null); Shutdown(create);

        string validGateway = new string('界', 128);
        Assert.That(System.Text.Encoding.UTF8.GetByteCount(validGateway), Is.EqualTo(384));
        var recovery = Runtime(new Provider { Token = 8 }); ZoneLifecycleAuthorityHandle opened = null;
        Assert.That(recovery.TryOpenRecoveryBootstrap(Bootstrap(() => Id(70), expectedGatewayInstanceId: validGateway),
            _limits, outboxPath, c => opened = c.Authority), Is.True);
        DrainUntil(recovery, () => opened != null);
        Assert.That(recovery.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId,
            out ZoneLifecycleRecoveryBootstrapOffer offer), Is.True);
        Assert.That(offer.ExpectedGatewayInstanceId, Is.EqualTo(validGateway));
        Assert.That(Acknowledge(recovery, Claim(offer)),
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimAcknowledged));

        string[] invalidGateways = { new string('a', 129), new string('界', 171), "bad\ud800" };
        foreach (string invalid in invalidGateways)
        {
            Assert.Throws<ArgumentException>(() => Bootstrap(expectedGatewayInstanceId: invalid));
            Assert.Throws<ArgumentException>(() => new ZoneLifecycleRecoveryBootstrapOffer(offer.OriginalC2,
                offer.RecoveryId, offer.Checkpoint, offer.RecoveryLease, invalid, 20));
            Assert.Throws<ArgumentException>(() => Claim(offer, gatewayInstanceId: invalid));
        }
        Assert.That(System.Text.Encoding.UTF8.GetByteCount(invalidGateways[1]), Is.EqualTo(513));
        Shutdown(recovery);
    }

    [Test]
    public void BootstrapRestartReusesTheDurableRecoveryIdentityWithoutASecondWrite()
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null); Shutdown(create);

        var first = Runtime(new Provider { Token = 8 }); ZoneLifecycleAuthorityHandle firstHandle = null;
        Assert.That(first.TryOpenRecoveryBootstrap(Bootstrap(() => Id(70)), _limits, outboxPath,
            c => firstHandle = c.Authority), Is.True);
        DrainUntil(first, () => firstHandle != null);
        Assert.That(first.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out ZoneLifecycleRecoveryBootstrapOffer firstOffer), Is.True);
        Shutdown(first);

        int factoryCalls = 0; var second = Runtime(new Provider { Token = 9 }); ZoneLifecycleAuthorityHandle secondHandle = null;
        Assert.That(second.TryOpenRecoveryBootstrap(Bootstrap(() => { factoryCalls++; return Id(71); }), _limits,
            outboxPath, c => secondHandle = c.Authority), Is.True);
        DrainUntil(second, () => secondHandle != null);
        Assert.That(factoryCalls, Is.Zero);
        Assert.That(second.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out ZoneLifecycleRecoveryBootstrapOffer secondOffer), Is.True);
        Assert.That(secondOffer.RecoveryId, Is.EqualTo(firstOffer.RecoveryId));
        Assert.That(secondOffer.Checkpoint.CurrentGeneration, Is.EqualTo(firstOffer.Checkpoint.CurrentGeneration));
        Assert.That(secondOffer.Checkpoint.CurrentSha256, Is.EqualTo(firstOffer.Checkpoint.CurrentSha256));
        Assert.That(secondOffer.Checkpoint.CurrentBytes, Is.EqualTo(firstOffer.Checkpoint.CurrentBytes));
        Assert.That(secondOffer.Checkpoint.CurrentBytes, Is.EqualTo(firstOffer.Checkpoint.CurrentBytes));
        Shutdown(second);
    }

    [TestCase(1, false)]
    [TestCase(2, false)]
    [TestCase(3, true)]
    public void BootstrapRecoveryIdentityFlushCrashResumesOnlyTheDurableGeneration(int boundary, bool firstIdentityDurable)
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null); Shutdown(create);
        byte[] outboxBefore = File.ReadAllBytes(outboxPath);

        int firstFactoryCalls = 0;
        var crashProvider = new Provider { Token = 8, LifecycleFaults = new LifecycleCrash(boundary) };
        var crashing = Runtime(crashProvider); ZonePlacementOutboxCompletion failed = null;
        Assert.That(crashing.TryOpenRecoveryBootstrap(Bootstrap(() => { firstFactoryCalls++; return Id(70); }),
            _limits, outboxPath, c => failed = c), Is.True);
        DrainUntil(crashing, () => failed != null);
        Assert.That(failed.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(firstFactoryCalls, Is.EqualTo(1));
        Assert.That(crashing.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed));
        Shutdown(crashing);

        int resumedFactoryCalls = 0;
        var resumed = Runtime(new Provider { Token = 9 }); ZoneLifecycleAuthorityHandle recovered = null;
        Assert.That(resumed.TryOpenRecoveryBootstrap(Bootstrap(() => { resumedFactoryCalls++; return Id(71); }),
            _limits, outboxPath, c => recovered = c.Authority), Is.True);
        DrainUntil(resumed, () => recovered != null);
        Assert.That(resumed.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId,
            out ZoneLifecycleRecoveryBootstrapOffer offer), Is.True);
        Assert.That(offer.RecoveryId, Is.EqualTo(firstIdentityDurable ? Id(70) : Id(71)));
        Assert.That(resumedFactoryCalls, Is.EqualTo(firstIdentityDurable ? 0 : 1));
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(offer.Checkpoint.CurrentBytes, out ZoneLifecycleAuthorityRecord record), Is.True);
        Assert.That(record.Correlations.RecoveryId, Is.EqualTo(offer.RecoveryId));
        Shutdown(resumed);
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(outboxBefore));
    }

    [TestCase("Prepared")]
    [TestCase("ClaimPending")]
    [TestCase("Claimed")]
    [TestCase("CheckpointPending")]
    [TestCase("CheckpointApplied")]
    public void RecoveryProofRefreshPreservesTheRetainedStateAndInvalidatesOldExchange(string phase)
    {
        RefreshRecovery recovery = OpenRefreshRecovery(phase);
        ZoneLifecycleRecoveryProofRefreshState expectedState = phase switch
        {
            "Prepared" => ZoneLifecycleRecoveryProofRefreshState.Prepared,
            "ClaimPending" => ZoneLifecycleRecoveryProofRefreshState.ClaimPending,
            "CheckpointPending" => ZoneLifecycleRecoveryProofRefreshState.CheckpointPending,
            _ => ZoneLifecycleRecoveryProofRefreshState.Claimed,
        };
        ZoneLifecycleRecoveryRequestKind expectedRequestKind = recovery.RequestKind;
        ZoneLifecycleAuthorityCheckpointProof checkpointBefore = recovery.Authority.CaptureCheckpointProof();
        ZoneLifecycleAuthorityRecord recordBefore = recovery.Authority.Current;
        ZoneLifecycleRecoveryRequestSnapshot oldRequest = CaptureRefreshRequest(recovery);
        long proofRevision = oldRequest.ProofRevision;
        long ownerBindingRevision = oldRequest.OwnerBindingRevision;
        string attemptId = oldRequest.BootstrapAttemptId;
        ZoneLifecycleRecoveryClaimAcknowledgement claimBefore = recovery.Authority.RecoveryClaim;

        Assert.That(recovery.Runtime.TryCaptureRecoveryProofRefresh(_identity.PlacementId,
            out ZoneLifecycleRecoveryProofRefreshCapability refresh), Is.True);
        Assert.That(refresh.State, Is.EqualTo(expectedState));
        Assert.That(recovery.Runtime.TryCaptureRecoveryProofRefresh(_identity.PlacementId,
            out ZoneLifecycleRecoveryProofRefreshCapability duplicate), Is.True);
        Assert.That(duplicate, Is.SameAs(refresh), "one retained phase exposes one refresh capability");

        int callerThread = Thread.CurrentThread.ManagedThreadId;
        recovery.Provider.ExpiresUtc = oldRequest.RecoveryLease.ExpiresUtc.AddMinutes(1);
        ZonePlacementOutboxCompletion completion = null;
        Assert.That(recovery.Runtime.TryRefreshRecoveryProof(refresh, value => completion = value), Is.True);
        DrainUntil(recovery.Runtime, () => completion != null);
        Assert.That(completion.Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryProofRefreshed));
        Assert.That(recovery.Provider.LastRefreshThreadId, Is.Not.EqualTo(callerThread),
            "the authoritative refresh runs only on the persistence worker");
        Assert.That(recovery.Runtime.TryRefreshRecoveryProof(refresh), Is.False,
            "the old capability is consumed by the proof revision change");

        ZoneLifecycleRecoveryRequestSnapshot currentRequest = CaptureRefreshRequest(recovery);
        Assert.That(currentRequest.Kind, Is.EqualTo(expectedRequestKind));
        Assert.That(currentRequest.BootstrapAttemptId, Is.EqualTo(attemptId));
        Assert.That(currentRequest.ProofRevision, Is.EqualTo(proofRevision + 1));
        Assert.That(currentRequest.OwnerBindingRevision, Is.EqualTo(ownerBindingRevision));
        Assert.That(currentRequest.RecoveryLease.ExpiresUtc,
            Is.GreaterThan(oldRequest.RecoveryLease.ExpiresUtc));
        Assert.That(recovery.Authority.Current.Generation, Is.EqualTo(recordBefore.Generation));
        Assert.That(recovery.Authority.Current.Correlations.RecoveryId,
            Is.EqualTo(recordBefore.Correlations.RecoveryId));
        Assert.That(recovery.Authority.CaptureCheckpointProof().CurrentBytes,
            Is.EqualTo(checkpointBefore.CurrentBytes));
        Assert.That(recovery.Authority.CaptureCheckpointProof().CurrentSha256,
            Is.EqualTo(checkpointBefore.CurrentSha256));
        Assert.That(recovery.Authority.RecoveryClaim == null ? claimBefore == null :
            recovery.Authority.RecoveryClaim.EqualsExact(claimBefore), Is.True);

        AssertOldRefreshExchangeRejected(recovery, oldRequest);
        AssertRecoveryStillOwnsOnlySlot(recovery.Runtime);
        Shutdown(recovery.Runtime);
    }

    [TestCase("before")]
    [TestCase("after")]
    [TestCase("holder")]
    [TestCase("unavailable")]
    [TestCase("fault")]
    public void RecoveryProofRefreshFailureRetainsTheExactCapabilityForAWorkerRetry(string failure)
    {
        RefreshRecovery recovery = OpenRefreshRecovery("ClaimPending");
        ZoneLifecycleRecoveryRequestSnapshot oldRequest = CaptureRefreshRequest(recovery);
        Assert.That(recovery.Runtime.TryCaptureRecoveryProofRefresh(_identity.PlacementId,
            out ZoneLifecycleRecoveryProofRefreshCapability refresh), Is.True);
        ZoneLifecycleAuthorityCheckpointProof checkpointBefore = recovery.Authority.CaptureCheckpointProof();
        string holder = recovery.Provider.HolderId;
        recovery.Provider.ExpiresUtc = oldRequest.RecoveryLease.ExpiresUtc.AddMinutes(1);
        if (failure == "before")
            recovery.Provider.BeforeRefresh = _ => recovery.Provider.Current = false;
        else if (failure == "after")
            recovery.Provider.AfterRefresh = () => recovery.Provider.Current = false;
        else if (failure == "holder")
            recovery.Provider.HolderId = "replacement-holder";
        else if (failure == "unavailable")
            recovery.Provider.ProofAvailable = false;
        else
            recovery.Provider.BeforeRefresh = _ => throw new IOException("injected proof refresh failure");

        ZonePlacementOutboxCompletion unavailable = null;
        Assert.That(recovery.Runtime.TryRefreshRecoveryProof(refresh, value => unavailable = value), Is.True);
        DrainUntil(recovery.Runtime, () => unavailable != null);
        Assert.That(unavailable.Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryProofRefreshUnavailable));
        Assert.That(recovery.Authority.RecoveryClaimPending, Is.True);
        Assert.That(recovery.Authority.CaptureCheckpointProof().CurrentBytes,
            Is.EqualTo(checkpointBefore.CurrentBytes));
        if (failure == "before" || failure == "after")
        {
            Assert.That(recovery.Runtime.TryCaptureRecoveryProofRefresh(_identity.PlacementId, out _), Is.False,
                "a lost Recovery lease exposes no refresh capability until it is current again");
            recovery.Provider.Current = true;
        }
        Assert.That(recovery.Runtime.TryCaptureRecoveryProofRefresh(_identity.PlacementId,
            out ZoneLifecycleRecoveryProofRefreshCapability retained), Is.True);
        Assert.That(retained, Is.SameAs(refresh));
        AssertRecoveryStillOwnsOnlySlot(recovery.Runtime);

        recovery.Provider.BeforeRefresh = null;
        recovery.Provider.AfterRefresh = null;
        recovery.Provider.Current = true;
        recovery.Provider.ProofAvailable = true;
        recovery.Provider.HolderId = holder;
        ZonePlacementOutboxCompletion retried = null;
        Assert.That(recovery.Runtime.TryRefreshRecoveryProof(refresh, value => retried = value), Is.True);
        DrainUntil(recovery.Runtime, () => retried != null);
        Assert.That(retried.Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryProofRefreshed));
        ZoneLifecycleRecoveryRequestSnapshot currentRequest = CaptureRefreshRequest(recovery);
        Assert.That(currentRequest.ProofRevision, Is.EqualTo(oldRequest.ProofRevision + 1));
        Assert.That(currentRequest.RecoveryLease.ExpiresUtc,
            Is.EqualTo(recovery.Provider.ExpiresUtc));
        Shutdown(recovery.Runtime);
    }

    [Test]
    public void RecoveryProofRefreshRequiresStrictlyLaterProofAndRetainsOnRevisionOverflow()
    {
        RefreshRecovery recovery = OpenRefreshRecovery("ClaimPending");
        ZoneLifecycleRecoveryRequestSnapshot oldRequest = CaptureRefreshRequest(recovery);
        Assert.That(recovery.Runtime.TryCaptureRecoveryProofRefresh(_identity.PlacementId,
            out ZoneLifecycleRecoveryProofRefreshCapability refresh), Is.True);

        recovery.Provider.ExpiresUtc = oldRequest.RecoveryLease.ExpiresUtc;
        ZonePlacementOutboxCompletion sameExpiry = null;
        Assert.That(recovery.Runtime.TryRefreshRecoveryProof(refresh, value => sameExpiry = value), Is.True);
        DrainUntil(recovery.Runtime, () => sameExpiry != null);
        Assert.That(sameExpiry.Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryProofRefreshUnavailable));
        Assert.That(recovery.Runtime.TryCaptureRecoveryProofRefresh(_identity.PlacementId,
            out ZoneLifecycleRecoveryProofRefreshCapability retained), Is.True);
        Assert.That(retained, Is.SameAs(refresh));

        FieldInfo proofRevisionField = typeof(ZoneLifecycleAuthorityHandle).GetField("_proofRevision",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(proofRevisionField, Is.Not.Null);
        proofRevisionField.SetValue(recovery.Authority, long.MaxValue);
        Assert.That(recovery.Runtime.TryCaptureRecoveryProofRefresh(_identity.PlacementId, out _), Is.False);
        Assert.That(recovery.Authority.RecoveryClaimPending, Is.True);
        AssertRecoveryStillOwnsOnlySlot(recovery.Runtime);
        Shutdown(recovery.Runtime);
    }

    [Test]
    public void RecoveryStateTransitionSupersedesAnUnusedRefreshCapability()
    {
        TypedRecovery recovery = OpenTypedRecovery();
        Assert.That(recovery.Runtime.TryCaptureRecoveryProofRefresh(_identity.PlacementId,
            out ZoneLifecycleRecoveryProofRefreshCapability pending), Is.True);
        Assert.That(pending.State, Is.EqualTo(ZoneLifecycleRecoveryProofRefreshState.ClaimPending));

        ZoneLifecycleRecoveryClaimAcknowledgement claim = ApplyCreate(recovery);
        Assert.That(recovery.Runtime.TryRefreshRecoveryProof(pending), Is.False);
        Assert.That(recovery.Runtime.TryCaptureRecoveryProofRefresh(_identity.PlacementId,
            out ZoneLifecycleRecoveryProofRefreshCapability claimed), Is.True);
        Assert.That(claimed, Is.Not.SameAs(pending));
        Assert.That(claimed.State, Is.EqualTo(ZoneLifecycleRecoveryProofRefreshState.Claimed));
        Assert.That(claimed.Claim.EqualsExact(claim), Is.True);
        Shutdown(recovery.Runtime);
    }

    [Test]
    public void ExpiredBootstrapProofRequiresWorkerRefreshBeforeOfferOrClaimCanProceed()
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null); Shutdown(create);

        DateTime now = DateTime.UtcNow;
        var provider = new Provider { Token = 8, ExpiresUtc = now.AddMinutes(1) };
        var recovery = Runtime(provider); ZoneLifecycleAuthorityHandle opened = null;
        Assert.That(recovery.TryOpenRecoveryBootstrap(Bootstrap(() => Id(70), () => now), _limits, outboxPath,
            c => opened = c.Authority), Is.True);
        DrainUntil(recovery, () => opened != null);
        Assert.That(recovery.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out ZoneLifecycleRecoveryBootstrapOffer originalOffer), Is.True);

        now = now.AddMinutes(2); provider.ExpiresUtc = now.AddSeconds(-1);
        Assert.That(recovery.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out _), Is.False);
        Assert.That(Acknowledge(recovery, Claim(originalOffer)),
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimRejected));
        ZonePlacementOutboxCompletion unavailable = null;
        Assert.That(recovery.TryRefreshRecoveryBootstrapOffer(_identity.PlacementId, c => unavailable = c), Is.True);
        DrainUntil(recovery, () => unavailable != null);
        Assert.That(unavailable.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapOfferRefreshUnavailable));
        Assert.That(opened.RecoveryClaimPending, Is.True);

        provider.ExpiresUtc = now.AddMinutes(2);
        Assert.That(Acknowledge(recovery, Claim(originalOffer)),
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimRejected),
            "refreshing the underlying lease must not make an expired frozen offer authoritative");
        ZonePlacementOutboxCompletion refreshed = null;
        Assert.That(recovery.TryRefreshRecoveryBootstrapOffer(_identity.PlacementId, c => refreshed = c), Is.True);
        DrainUntil(recovery, () => refreshed != null);
        Assert.That(refreshed.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapOfferRefreshed));
        Assert.That(recovery.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out ZoneLifecycleRecoveryBootstrapOffer freshOffer), Is.True);
        Assert.That(freshOffer.RecoveryId, Is.EqualTo(originalOffer.RecoveryId));
        Assert.That(freshOffer.Checkpoint.CurrentSha256, Is.EqualTo(originalOffer.Checkpoint.CurrentSha256));
        Assert.That(freshOffer.RecoveryLease.ExpiresUtc, Is.GreaterThan(originalOffer.RecoveryLease.ExpiresUtc));
        Assert.That(Acknowledge(recovery, Claim(freshOffer)),
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimAcknowledged));
        Shutdown(recovery);
    }

    [Test]
    public void ClaimAcknowledgementRechecksTheExactOwnerOnTheWorkerBeforeChangingState()
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null); Shutdown(create);

        var provider = new Provider { Token = 8 };
        var recovery = Runtime(provider); ZoneLifecycleAuthorityHandle opened = null;
        Assert.That(recovery.TryOpenRecoveryBootstrap(Bootstrap(() => Id(70)), _limits, outboxPath,
            c => opened = c.Authority), Is.True);
        DrainUntil(recovery, () => opened != null);
        Assert.That(recovery.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId,
            out ZoneLifecycleRecoveryBootstrapOffer offer), Is.True);
        int frameThread = Thread.CurrentThread.ManagedThreadId;

        provider.Current = false;
        Assert.That(Acknowledge(recovery, Claim(offer)),
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimRejected));
        Assert.That(opened.RecoveryClaimPending, Is.True);
        provider.Current = true; provider.HolderId = "replacement-holder";
        Assert.That(Acknowledge(recovery, Claim(offer)),
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimRejected));
        Assert.That(opened.RecoveryClaimPending, Is.True);

        provider.HolderId = IdN(89);
        Assert.That(Acknowledge(recovery, Claim(offer)),
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryClaimAcknowledged));
        Assert.That(opened.RecoveryClaimPending, Is.False);
        Assert.That(provider.LastRefreshThreadId, Is.Not.EqualTo(frameThread),
            "the authoritative lease refresh must remain on the persistence worker");
        Shutdown(recovery);
    }

    [Test]
    public void BootstrapValidatesOutboxAndAuthoritativeRecoveryLeaseBeforeWritingIdentity()
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null); Shutdown(create);
        byte[] sidecarBefore = File.ReadAllBytes(SidecarPath()), outboxBefore = File.ReadAllBytes(outboxPath);
        File.Delete(outboxPath);

        int missingFactoryCalls = 0; var missing = Runtime(new Provider { Token = 8 }); ZonePlacementOutboxCompletion missingResult = null;
        Assert.That(missing.TryOpenRecoveryBootstrap(Bootstrap(() => { missingFactoryCalls++; return Id(70); }), _limits,
            outboxPath, c => missingResult = c), Is.True);
        DrainUntil(missing, () => missingResult != null);
        Assert.That(missingResult.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(missingFactoryCalls, Is.Zero);
        Assert.That(File.ReadAllBytes(SidecarPath()), Is.EqualTo(sidecarBefore));
        Shutdown(missing);

        File.WriteAllBytes(outboxPath, outboxBefore);
        int leaseFactoryCalls = 0; var rejected = Runtime(new Provider { Token = 9, ProofAvailable = false });
        ZonePlacementOutboxCompletion rejectedResult = null;
        Assert.That(rejected.TryOpenRecoveryBootstrap(Bootstrap(() => { leaseFactoryCalls++; return Id(71); }), _limits,
            outboxPath, c => rejectedResult = c), Is.True);
        DrainUntil(rejected, () => rejectedResult != null);
        Assert.That(rejectedResult.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(leaseFactoryCalls, Is.Zero);
        Assert.That(File.ReadAllBytes(SidecarPath()), Is.EqualTo(sidecarBefore));
        Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(outboxBefore));
        Shutdown(rejected);

        var wrongIdentity = new ZoneOutboxIdentity(Id(44), _identity.RuntimeGeneration,
            _identity.UserId, _identity.SessionEpoch, _identity.PlacementId);
        var invalidProofs = new[]
        {
            new Provider { Token = 8, ProofIdentity = wrongIdentity },
            new Provider { Token = 8, HolderId = "" },
            new Provider { Token = 8, RequestId = "" },
            new Provider { Token = 8, ExpiresUtc = DateTime.SpecifyKind(DateTime.UtcNow.AddHours(1), DateTimeKind.Local) }
        };
        foreach (Provider invalidProof in invalidProofs)
        {
            int invalidFactoryCalls = 0; var invalid = Runtime(invalidProof); ZonePlacementOutboxCompletion invalidResult = null;
            Assert.That(invalid.TryOpenRecoveryBootstrap(Bootstrap(() => { invalidFactoryCalls++; return Id(72); }),
                _limits, outboxPath, c => invalidResult = c), Is.True);
            DrainUntil(invalid, () => invalidResult != null);
            Assert.That(invalidResult.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
            Assert.That(invalidFactoryCalls, Is.Zero, "invalid proof must be rejected before generating a RecoveryId");
            Assert.That(File.ReadAllBytes(SidecarPath()), Is.EqualTo(sidecarBefore));
            Assert.That(File.ReadAllBytes(outboxPath), Is.EqualTo(outboxBefore));
            Shutdown(invalid);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void BootstrapKeepsConfirmedAuthorityImmutableAndOnlyOffersExistingRecoveryIdentity(bool withRecoveryId)
    {
        string outboxPath = OutboxPath(); var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle authority = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => authority = c.Authority), Is.True);
        DrainUntil(create, () => authority != null);
        AdvanceToConfirmed(create, authority, withRecoveryId);
        ZoneLifecycleAuthorityCheckpointProof confirmed = authority.CaptureCheckpointProof();
        Shutdown(create);

        int factoryCalls = 0; var recovery = Runtime(new Provider { Token = 8 }); ZoneLifecycleAuthorityHandle opened = null;
        Assert.That(recovery.TryOpenRecoveryBootstrap(Bootstrap(() => { factoryCalls++; return Id(72); }), _limits,
            outboxPath, c => opened = c.Authority), Is.True);
        DrainUntil(recovery, () => opened != null);
        Assert.That(factoryCalls, Is.Zero, "terminal records never introduce a RecoveryId");
        Assert.That(opened.Current.Generation, Is.EqualTo(confirmed.CurrentGeneration));
        Assert.That(opened.CaptureCheckpointProof().CurrentBytes, Is.EqualTo(confirmed.CurrentBytes));
        Assert.That(opened.CaptureCheckpointProof().CurrentSha256, Is.EqualTo(confirmed.CurrentSha256));
        Assert.That(recovery.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId, out ZoneLifecycleRecoveryBootstrapOffer offer),
            Is.EqualTo(withRecoveryId));
        Assert.That(opened.RecoveryBootstrapTerminal, Is.EqualTo(!withRecoveryId));
        Assert.That(recovery.TryReadOldestPending(_identity.PlacementId), Is.False);
        Assert.That(recovery.TryPersistLifecycleAuthority(_identity.PlacementId, opened.Current), Is.False);
        if (withRecoveryId)
        {
            Assert.That(offer.RecoveryId, Is.EqualTo(Id(70)));
            Assert.That(offer.Checkpoint.CurrentGeneration, Is.EqualTo(confirmed.CurrentGeneration));
            Assert.That(offer.Checkpoint.CurrentSha256, Is.EqualTo(confirmed.CurrentSha256));
        }
        Shutdown(recovery);
    }

    [Test]
    public void LifecycleRetirementTransfersMetadataLockAndLeaseExactlyOnce()
    {
        string outboxPath = OutboxPath(); var provider = new Provider(); var runtime = Runtime(provider);
        ZoneLifecycleAuthorityHandle authority = null;
        Assert.That(runtime.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => authority = c.Authority), Is.True);
        DrainUntil(runtime, () => authority != null);
        AdvanceToDrainIntent(runtime, authority);
        Assert.That(runtime.RequestSeal(_identity.PlacementId), Is.True);
        DrainUntil(runtime, () => runtime.GetState(_identity.PlacementId) == ZonePlacementOutboxState.CloseEligible);
        AdvanceToRetirementAccepted(runtime, authority);

        Assert.That(runtime.TryReserveSourceRetirement(_identity.PlacementId, 0, out ZonePlacementSourceRetireTicket ticket), Is.True);
        Assert.That(runtime.TryCommitSourceRetirement(ticket, _ => { }), Is.False, "legacy retirement may not dispose lifecycle metadata");
        Assert.That(provider.DisposeCount, Is.Zero);
        Assert.That(runtime.TryReserveSourceRetirement(_identity.PlacementId, 0, out ticket), Is.True);
        ZoneLifecycleMetadataRetirementOwnership ownership = null; int takeCount = 0;
        Assert.That(runtime.TryCommitLifecycleSourceRetirement(ticket, completion =>
        {
            ownership = completion.TakeLifecycleRetirementOwnership();
            if (ownership != null) takeCount++;
            Assert.That(completion.TakeLifecycleRetirementOwnership(), Is.Null);
        }), Is.True);
        DrainUntil(runtime, () => ownership != null);
        Assert.That(takeCount, Is.EqualTo(1));
        Assert.That(runtime.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed));
        Assert.That(provider.DisposeCount, Is.Zero);
        using (File.Open(outboxPath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        using (var competing = Sidecar()) Assert.Throws<IOException>(() => competing.OpenExisting(out _));
        Assert.That(ownership.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.RetirementAccepted));
        ownership.Dispose();
        Assert.That(provider.DisposeCount, Is.EqualTo(1));
        using (var reopened = Sidecar()) Assert.That(reopened.OpenExisting(out ZoneLifecycleAuthorityRecord current), Is.EqualTo(ZoneLifecycleAuthorityLoad.Valid));
        Shutdown(runtime);
        Assert.That(provider.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public void UnclaimedLifecycleRetirementOwnershipIsDisposedByCompletionDrain()
    {
        string outboxPath = OutboxPath(); var provider = new Provider(); var runtime = Runtime(provider);
        ZoneLifecycleAuthorityHandle authority = null;
        Assert.That(runtime.TryOpenAuthorized(Authorized(), _limits, outboxPath, c => authority = c.Authority), Is.True);
        DrainUntil(runtime, () => authority != null); AdvanceToDrainIntent(runtime, authority);
        Assert.That(runtime.RequestSeal(_identity.PlacementId), Is.True);
        DrainUntil(runtime, () => runtime.GetState(_identity.PlacementId) == ZonePlacementOutboxState.CloseEligible);
        AdvanceToRetirementAccepted(runtime, authority);
        Assert.That(runtime.TryReserveSourceRetirement(_identity.PlacementId, 0, out ZonePlacementSourceRetireTicket ticket), Is.True);
        bool completed = false;
        Assert.That(runtime.TryCommitLifecycleSourceRetirement(ticket, _ => completed = true), Is.True);
        DrainUntil(runtime, () => completed);
        Assert.That(provider.DisposeCount, Is.EqualTo(1));
        using (var reopened = Sidecar()) Assert.That(reopened.OpenExisting(out _), Is.EqualTo(ZoneLifecycleAuthorityLoad.Valid));
        Shutdown(runtime);
    }

    private ZonePlacementOutboxRuntime Runtime(Provider provider) => new ZonePlacementOutboxRuntime(provider, 1, 2, 8192);
    private ZoneLifecycleFullC2 C2(string sessionId = "session", string userId = "user", string authSessionId = null,
        long sessionEpoch = 2, long consumerEpoch = 3, string consumerClaimId = null,
        string gatewayInstanceId = "gateway", long routingOwnerFencingToken = 4, string placementId = null,
        string zoneId = null, string zoneName = "zone", long zoneGeneration = 5,
        string admissionAttemptId = null, string admissionPurpose = "Initial", string transferId = "") =>
        new ZoneLifecycleFullC2(2, sessionId, userId, authSessionId ?? Id(1), sessionEpoch, consumerEpoch,
            consumerClaimId ?? Id(2), gatewayInstanceId, routingOwnerFencingToken, placementId ?? Id(3),
            zoneId ?? Id(4), zoneName, zoneGeneration, admissionAttemptId ?? Id(5), admissionPurpose, transferId);
    private ZoneLifecycleAuthorizedOpenRequest Authorized() => new ZoneLifecycleAuthorizedOpenRequest(_c2, _directory, 1, ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(1));
    private ZoneLifecycleRecoveryOpenRequest Recovery(long generation, string hash) => new ZoneLifecycleRecoveryOpenRequest(_c2, _directory, 1, ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(1), generation, hash);
    private ZoneLifecycleRecoveryBootstrapOpenRequest Bootstrap(Func<string> recoveryIdFactory = null,
        Func<DateTime> utcNow = null, string expectedGatewayInstanceId = "recovery-gateway") =>
        new ZoneLifecycleRecoveryBootstrapOpenRequest(_c2, _directory, 1,
            ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(1), expectedGatewayInstanceId, 20,
            recoveryIdFactory, utcNow);
    private ZoneLifecycleRecoveryBootstrapPrepareRequest Prepare(Func<DateTime> utcNow = null) =>
        new ZoneLifecycleRecoveryBootstrapPrepareRequest(_c2, _directory, 1,
            ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(1), utcNow);
    private ZoneLifecycleRecoveryBootstrapOwnerBinding Owner(Func<string> recoveryIdFactory = null,
        string expectedGatewayInstanceId = "recovery-gateway") =>
        new ZoneLifecycleRecoveryBootstrapOwnerBinding(_c2, expectedGatewayInstanceId, 20,
            recoveryIdFactory);

    private TypedRecovery OpenTypedRecovery()
    {
        string outboxPath = OutboxPath();
        var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
        Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath,
            c => original = c.Authority), Is.True);
        DrainUntil(create, () => original != null); Shutdown(create);

        var provider = new Provider { Token = 8 };
        var runtime = Runtime(provider); ZonePlacementOutboxCompletion preparedCompletion = null;
        Assert.That(runtime.TryPrepareRecoveryBootstrap(Prepare(), _limits, outboxPath,
            c => preparedCompletion = c), Is.True);
        DrainUntil(runtime, () => preparedCompletion != null);
        ZoneLifecycleRecoveryBootstrapPrepared prepared = preparedCompletion.RecoveryBootstrapPrepared;
        Assert.That(runtime.TryCaptureRecoveryBootstrapHelloDraft(_identity.PlacementId,
            out ZoneLifecycleRecoveryRequestDraft helloDraft), Is.True);
        Assert.That(runtime.TryCaptureRecoveryBootstrapHelloDraft(_identity.PlacementId,
            out ZoneLifecycleRecoveryRequestDraft duplicateHelloDraft), Is.True);
        Assert.That(duplicateHelloDraft, Is.SameAs(helloDraft));
        ZoneLifecycleRecoveryRequestSnapshot hello = BindRequest(runtime, helloDraft);
        Assert.That(runtime.TryBindRecoveryRequest(_identity.PlacementId, helloDraft,
            hello.RequestSha256, out ZoneLifecycleRecoveryRequestSnapshot duplicateHello), Is.True);
        Assert.That(duplicateHello, Is.SameAs(hello));
        Assert.That(runtime.TryBindRecoveryRequest(_identity.PlacementId, helloDraft, Hash('f'), out _), Is.False,
            "the bootstrap attempt retains one concrete packet digest");
        Assert.That(runtime.TryGetRecoveryRegistrationIssuer(_identity.PlacementId,
            out ZoneLifecycleRecoveryRegistrationIssuer issuer), Is.True);
        ZoneLifecycleRecoveryRegistrationIssuer.Capability capability = issuer.Replace();
        ZoneLifecycleRecoveryRegistrationEcho registration = Registration("recovery-gateway", 20, 1);
        var binding = new ZoneLifecycleRecoveryInitialOwnerBinding(hello, Owner(() => Id(70)),
            capability, registration, 1);
        ZonePlacementOutboxCompletion entered = null;
        Assert.That(runtime.TryEnterRecoveryBootstrap(prepared, binding, c => entered = c), Is.True);
        DrainUntil(runtime, () => entered != null);
        Assert.That(entered.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryBootstrapEntered));
        Assert.That(runtime.TryCaptureRecoveryBootstrapOffer(_identity.PlacementId,
            out ZoneLifecycleRecoveryBootstrapOffer offer), Is.True);
        return new TypedRecovery(runtime, provider, prepared.Authority, issuer, capability, registration, offer);
    }

    private RefreshRecovery OpenRefreshRecovery(string phase)
    {
        if (phase == "Prepared")
        {
            string outboxPath = OutboxPath();
            var create = Runtime(new Provider()); ZoneLifecycleAuthorityHandle original = null;
            Assert.That(create.TryOpenAuthorized(Authorized(), _limits, outboxPath,
                completion => original = completion.Authority), Is.True);
            DrainUntil(create, () => original != null); Shutdown(create);

            var provider = new Provider { Token = 8 };
            var runtime = Runtime(provider); ZonePlacementOutboxCompletion completion = null;
            Assert.That(runtime.TryPrepareRecoveryBootstrap(Prepare(), _limits, outboxPath,
                value => completion = value), Is.True);
            DrainUntil(runtime, () => completion != null);
            return new RefreshRecovery(runtime, provider,
                completion.RecoveryBootstrapPrepared.Authority,
                completion.RecoveryBootstrapPrepared, null, null, null,
                ZoneLifecycleRecoveryRequestKind.BootstrapHello);
        }

        TypedRecovery typed = OpenTypedRecovery();
        ZoneLifecycleRecoveryClaimAcknowledgement claim = null;
        if (phase != "ClaimPending") claim = ApplyCreate(typed);
        if (phase == "CheckpointPending" || phase == "CheckpointApplied")
        {
            ZoneLifecycleAuthorityRecord current = typed.Authority.Current;
            var open = new ZoneLifecycleOutboxSnapshot(current.OriginalC2.PlacementIdentity(),
                ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
            Persist(typed.Runtime, typed.Authority,
                Record(current, current.Generation + 1, ZoneLifecycleAuthorityPhase.CommitIntent, open));
            if (phase == "CheckpointApplied")
            {
                ZoneLifecycleRecoveryRequestSnapshot request = CaptureRequest(typed,
                    ZoneLifecycleRecoveryRequestKind.CheckpointRequest);
                ZoneLifecycleRecoveryClaimAcknowledgement checkpoint = Claim(typed.Offer, request,
                    typed.Registration, claim.RecoveryEpoch, claim.ClaimVersion + 1);
                Assert.That(ApplyTyped(typed.Runtime, Ack(ZoneLifecycleRecoveryClaimAckKind.Checkpoint,
                    request, typed.Capability, typed.Registration, 1, claim, checkpoint)).Kind,
                    Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied));
                claim = checkpoint;
            }
        }
        ZoneLifecycleRecoveryRequestKind kind = phase == "ClaimPending" ?
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer :
            phase == "CheckpointPending" ? ZoneLifecycleRecoveryRequestKind.CheckpointRequest :
            ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer;
        return new RefreshRecovery(typed.Runtime, typed.Provider, typed.Authority, null,
            typed.Capability, typed.Registration, claim, kind, typed.Offer);
    }

    private ZoneLifecycleRecoveryRequestSnapshot CaptureRefreshRequest(RefreshRecovery recovery)
    {
        if (recovery.RequestKind == ZoneLifecycleRecoveryRequestKind.BootstrapHello)
            return CaptureHello(recovery.Runtime);
        Assert.That(recovery.Runtime.TryCaptureRecoveryRequestDraft(_identity.PlacementId,
            recovery.RequestKind, recovery.Capability,
            out ZoneLifecycleRecoveryRequestDraft draft), Is.True);
        return BindRequest(recovery.Runtime, draft);
    }

    private void AssertOldRefreshExchangeRejected(RefreshRecovery recovery,
        ZoneLifecycleRecoveryRequestSnapshot oldRequest)
    {
        Assert.That(recovery.Runtime.TryBindRecoveryRequest(_identity.PlacementId,
            oldRequest.Draft, oldRequest.RequestSha256, out _), Is.False);
        if (oldRequest.Kind == ZoneLifecycleRecoveryRequestKind.BootstrapHello)
        {
            Assert.That(recovery.Runtime.TryGetRecoveryRegistrationIssuer(_identity.PlacementId,
                out ZoneLifecycleRecoveryRegistrationIssuer issuer), Is.True);
            ZoneLifecycleRecoveryRegistrationIssuer.Capability capability = issuer.Replace();
            int factoryCalls = 0;
            var stale = new ZoneLifecycleRecoveryInitialOwnerBinding(oldRequest,
                Owner(() => { factoryCalls++; return Id(70); }), capability,
                Registration("recovery-gateway", 20, 30), 1);
            Assert.That(recovery.Runtime.TryEnterRecoveryBootstrap(recovery.Prepared, stale), Is.False);
            Assert.That(factoryCalls, Is.Zero);
            return;
        }

        ZoneLifecycleRecoveryVerifiedClaimAck acknowledgement;
        if (oldRequest.Kind == ZoneLifecycleRecoveryRequestKind.RecoveryOffer)
        {
            ZoneLifecycleRecoveryClaimAcknowledgement created = Claim(recovery.Offer, oldRequest,
                recovery.Registration, 1, 1);
            acknowledgement = Ack(ZoneLifecycleRecoveryClaimAckKind.Create, oldRequest,
                recovery.Capability, recovery.Registration, 1, null, created);
        }
        else if (oldRequest.Kind == ZoneLifecycleRecoveryRequestKind.CheckpointRequest)
        {
            ZoneLifecycleRecoveryClaimAcknowledgement checkpoint = Claim(recovery.Offer, oldRequest,
                recovery.Registration, recovery.Claim.RecoveryEpoch, recovery.Claim.ClaimVersion + 1);
            acknowledgement = Ack(ZoneLifecycleRecoveryClaimAckKind.Checkpoint, oldRequest,
                recovery.Capability, recovery.Registration, 1, recovery.Claim, checkpoint);
        }
        else
        {
            acknowledgement = Ack(ZoneLifecycleRecoveryClaimAckKind.ClaimedSameOwnerRebind, oldRequest,
                recovery.Capability, recovery.Registration, 1, recovery.Claim, recovery.Claim);
        }
        Assert.That(recovery.Runtime.TryApplyRecoveryClaimAck(_identity.PlacementId,
            acknowledgement), Is.False, "a response to the superseded proof cannot reach the worker");
    }

    private void AssertRecoveryStillOwnsOnlySlot(ZonePlacementOutboxRuntime runtime)
    {
        var other = new ZoneOutboxIdentity(Id(80), 1, "other", 1, Id(81));
        Assert.That(runtime.TryOpen(other, _limits, Path.Combine(_directory, "other.outbox"),
            ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.False,
            "proof refresh never releases or duplicates the retained A charge");
    }

    private ZoneLifecycleRecoveryRequestSnapshot CaptureHello(ZonePlacementOutboxRuntime runtime)
    {
        Assert.That(runtime.TryCaptureRecoveryBootstrapHelloDraft(_identity.PlacementId,
            out ZoneLifecycleRecoveryRequestDraft draft), Is.True);
        return BindRequest(runtime, draft);
    }

    private ZoneLifecycleRecoveryRequestSnapshot CaptureRequest(TypedRecovery recovery,
        ZoneLifecycleRecoveryRequestKind kind,
        ZoneLifecycleRecoveryRegistrationIssuer.Capability capability = null)
    {
        capability ??= recovery.Capability;
        Assert.That(recovery.Runtime.TryCaptureRecoveryRequestDraft(_identity.PlacementId,
            kind, capability, out ZoneLifecycleRecoveryRequestDraft draft), Is.True);
        return BindRequest(recovery.Runtime, draft);
    }

    private ZoneLifecycleRecoveryRequestSnapshot BindRequest(ZonePlacementOutboxRuntime runtime,
        ZoneLifecycleRecoveryRequestDraft draft)
    {
        LifecycleRecoveryWireBody packet = RequestPacket(draft);
        LifecycleRecoveryWirePacketKind kind = RequestWireKind(draft.Kind);
        Assert.That(LifecycleRecoveryWireRequestDigest.TryCompute(packet, kind,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string digest), Is.True);
        Assert.That(runtime.TryBindRecoveryRequest(_identity.PlacementId, draft, digest,
            out ZoneLifecycleRecoveryRequestSnapshot request), Is.True);
        Assert.That(LifecycleRecoveryWireRequestDigest.TryCompute(packet, kind,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string beforeSend), Is.True);
        Assert.That(beforeSend, Is.EqualTo(request.RequestSha256),
            "the concrete packet must still match its bound digest immediately before send");
        LifecycleRecoveryWireBody received = RoundTripRequestPacket(packet);
        Assert.That(LifecycleRecoveryWireRequestDigest.TryCompute(received, kind,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string receivedDigest), Is.True);
        Assert.That(receivedDigest, Is.EqualTo(request.RequestSha256),
            "the Gateway must recompute the same digest from the packet it actually received");
        return request;
    }

    private static LifecycleRecoveryWireBody RoundTripRequestPacket(LifecycleRecoveryWireBody packet)
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();
        LifecycleRecoveryWireBody received = null;
        switch (packet)
        {
            case ZoneLifecycleRecoveryBootstrapHello2Packet hello:
                processor.SubscribeReusable<ZoneLifecycleRecoveryBootstrapHello2Packet>(value => received = value);
                processor.Write(writer, hello);
                break;
            case ZoneLifecycleRecoveryOffer2Packet offer:
                processor.SubscribeReusable<ZoneLifecycleRecoveryOffer2Packet>(value => received = value);
                processor.Write(writer, offer);
                break;
            case ZoneLifecycleClaimRecoveryOffer2Packet claimOffer:
                processor.SubscribeReusable<ZoneLifecycleClaimRecoveryOffer2Packet>(value => received = value);
                processor.Write(writer, claimOffer);
                break;
            case ZoneLifecycleRecoveryCheckpointRequest2Packet checkpoint:
                processor.SubscribeReusable<ZoneLifecycleRecoveryCheckpointRequest2Packet>(value => received = value);
                processor.Write(writer, checkpoint);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(packet));
        }
        processor.ReadAllPackets(new NetDataReader(writer.Data, 0, writer.Length));
        Assert.That(received, Is.Not.Null);
        return received;
    }

    private static LifecycleRecoveryWireBody RequestPacket(ZoneLifecycleRecoveryRequestDraft draft)
    {
        LifecycleRecoveryWireBody packet = draft.Kind switch
        {
            ZoneLifecycleRecoveryRequestKind.BootstrapHello => new ZoneLifecycleRecoveryBootstrapHello2Packet(),
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer => new ZoneLifecycleRecoveryOffer2Packet(),
            ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer => new ZoneLifecycleClaimRecoveryOffer2Packet(),
            ZoneLifecycleRecoveryRequestKind.CheckpointRequest => new ZoneLifecycleRecoveryCheckpointRequest2Packet(),
            _ => throw new ArgumentOutOfRangeException(nameof(draft)),
        };
        packet.BootstrapAttemptId = draft.BootstrapAttemptId;
        packet.ProofRevision = draft.ProofRevision;
        packet.OwnerBindingRevision = draft.OwnerBindingRevision;

        var evidence = (LifecycleRecoveryPreparedEvidenceBody)packet;
        ZoneLifecycleAuthorityCheckpointProof checkpoint = draft.Checkpoint;
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(checkpoint.CurrentBytes,
            out ZoneLifecycleAuthorityRecord record), Is.True);
        ZoneOutboxLeaseProof lease = draft.RecoveryLease;
        ZoneLifecycleOutboxSnapshot outbox = draft.Outbox;
        evidence.OriginalAuthorityKey = ZoneLifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2);
        evidence.OriginalAuthoritySha256 = ZoneLifecycleRecoveryOriginalAuthorityKey.ComputeSha256(record.OriginalC2);
        evidence.ZoneId = record.OriginalC2.ZoneId;
        evidence.ZoneName = record.OriginalC2.ZoneName;
        evidence.ZoneGeneration = record.OriginalC2.ZoneGeneration;
        evidence.RecoveryLeaseHolderId = lease.HolderId;
        evidence.RecoveryLeaseRequestId = lease.RequestId;
        evidence.RecoveryLeaseZoneId = lease.Identity.ZoneId;
        evidence.RecoveryLeaseRuntimeGeneration = lease.Identity.RuntimeGeneration;
        evidence.RecoveryLeaseUserId = lease.Identity.UserId;
        evidence.RecoveryLeaseSessionEpoch = lease.Identity.SessionEpoch;
        evidence.RecoveryLeasePlacementId = lease.Identity.PlacementId;
        evidence.RecoveryLeaseMode = lease.Mode.ToString();
        evidence.RecoveryLeaseFencingToken = lease.FencingToken;
        evidence.RecoveryLeaseExpiresUnixMilliseconds = new DateTimeOffset(lease.ExpiresUtc).ToUnixTimeMilliseconds();
        evidence.CurrentAuthorityGeneration = checkpoint.CurrentGeneration;
        evidence.CurrentAuthoritySha256 = checkpoint.CurrentSha256;
        evidence.CurrentAuthorityBase64 = Convert.ToBase64String(checkpoint.CurrentBytes);
        evidence.HasPreviousAuthority = checkpoint.HasPrevious;
        evidence.PreviousAuthorityGeneration = checkpoint.HasPrevious ? checkpoint.PreviousGeneration : 0;
        evidence.PreviousAuthoritySha256 = checkpoint.HasPrevious ? checkpoint.PreviousSha256 : string.Empty;
        evidence.PreviousAuthorityBase64 = checkpoint.HasPrevious ?
            Convert.ToBase64String(checkpoint.PreviousBytes) : string.Empty;
        evidence.OutboxZoneId = outbox.Identity.ZoneId;
        evidence.OutboxRuntimeGeneration = outbox.Identity.ZoneGeneration;
        evidence.OutboxUserId = outbox.Identity.UserId;
        evidence.OutboxSessionEpoch = outbox.Identity.SessionEpoch;
        evidence.OutboxPlacementId = outbox.Identity.PlacementId;
        evidence.OutboxSealState = (int)outbox.SealState;
        evidence.OutboxLastIssuedSequence = outbox.LastIssuedSequence;
        evidence.OutboxLastAcknowledgedSequence = outbox.LastAcknowledgedSequence;
        evidence.OutboxFinalSequence = outbox.FinalSequence;

        if (packet is LifecycleRecoveryBoundEvidenceBody bound)
        {
            bound.RecoveryId = record.Correlations.RecoveryId;
            bound.GatewayInstanceId = draft.PreviousRegistration.GatewayInstanceId;
            bound.RoutingOwnerFencingToken = draft.PreviousRegistration.RoutingOwnerFencingToken;
            bound.ZoneRegistrationReference = draft.PreviousRegistration.ZoneRegistrationReference;
            bound.ZoneConnectionAttempt = draft.PreviousRegistration.ZoneConnectionAttempt;
            bound.GatewayHostGeneration = draft.PreviousRegistration.GatewayHostGeneration;
        }
        if (packet is LifecycleRecoveryClaimBody claim)
        {
            ZoneLifecycleRecoveryClaimAcknowledgement previous = draft.PreviousClaim;
            claim.ClaimUserId = previous.UserId;
            claim.ClaimRecoveryId = previous.RecoveryId;
            claim.ClaimOriginalAuthorityKey = previous.OriginalAuthorityKey;
            claim.ClaimOriginalAuthoritySha256 = previous.OriginalAuthoritySha256;
            claim.ClaimGatewayInstanceId = previous.GatewayInstanceId;
            claim.ClaimRoutingOwnerFencingToken = previous.RoutingOwnerFencingToken;
            claim.ClaimRecoveryEpoch = previous.RecoveryEpoch;
            claim.ClaimVersion = previous.ClaimVersion;
            claim.ClaimSidecarGeneration = previous.SidecarGeneration;
            claim.ClaimSidecarSha256 = previous.SidecarSha256;
            claim.ClaimMainPhase = previous.MainPhase;
            claim.ClaimPermitPhase = previous.PermitPhase;
            claim.ClaimRecoveryRole = previous.RecoveryRole;
            claim.ClaimOperationIntent = previous.OperationIntent;
            claim.ClaimRecoveryAction = previous.RecoveryAction;
            claim.ClaimCorrelationId = previous.CorrelationId;
            claim.ClaimAuthority = previous.Authority;
        }
        return packet;
    }

    private static LifecycleRecoveryWirePacketKind RequestWireKind(ZoneLifecycleRecoveryRequestKind kind) => kind switch
    {
        ZoneLifecycleRecoveryRequestKind.BootstrapHello => LifecycleRecoveryWirePacketKind.BootstrapHello,
        ZoneLifecycleRecoveryRequestKind.RecoveryOffer => LifecycleRecoveryWirePacketKind.RecoveryOffer,
        ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer => LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer,
        ZoneLifecycleRecoveryRequestKind.CheckpointRequest => LifecycleRecoveryWirePacketKind.CheckpointRequest,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private ZoneLifecycleRecoveryClaimAcknowledgement ApplyCreate(TypedRecovery recovery)
    {
        ZoneLifecycleRecoveryRequestSnapshot request = CaptureRequest(recovery,
            ZoneLifecycleRecoveryRequestKind.RecoveryOffer);
        ZoneLifecycleRecoveryClaimAcknowledgement claim = Claim(recovery.Offer, request,
            recovery.Registration, 1, 1);
        Assert.That(ApplyTyped(recovery.Runtime, Ack(ZoneLifecycleRecoveryClaimAckKind.Create,
            request, recovery.Capability, recovery.Registration, 1, null, claim)).Kind,
            Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleRecoveryTypedClaimApplied));
        return claim;
    }

    private ZonePlacementOutboxCompletion ApplyTyped(ZonePlacementOutboxRuntime runtime,
        ZoneLifecycleRecoveryVerifiedClaimAck acknowledgement)
    {
        ZonePlacementOutboxCompletion completion = null;
        Assert.That(runtime.TryApplyRecoveryClaimAck(_identity.PlacementId, acknowledgement,
            value => completion = value), Is.True);
        DrainUntil(runtime, () => completion != null);
        return completion;
    }

    private static ZoneLifecycleRecoveryVerifiedClaimAck Ack(ZoneLifecycleRecoveryClaimAckKind kind,
        ZoneLifecycleRecoveryRequestSnapshot request,
        ZoneLifecycleRecoveryRegistrationIssuer.Capability capability,
        ZoneLifecycleRecoveryRegistrationEcho registration, long ownerRevision,
        ZoneLifecycleRecoveryClaimAcknowledgement previous,
        ZoneLifecycleRecoveryClaimAcknowledgement claim) =>
        new ZoneLifecycleRecoveryVerifiedClaimAck(kind, request, capability, registration, ownerRevision,
            previous?.RecoveryEpoch ?? 0, previous?.ClaimVersion ?? 0, previous?.SidecarGeneration ?? 0,
            previous?.SidecarSha256 ?? string.Empty, claim);

    private static ZoneLifecycleRecoveryRegistrationEcho Registration(string gateway, long token, int seed) =>
        new ZoneLifecycleRecoveryRegistrationEcho(gateway, token, Id(500 + seed), seed, seed);

    private static string Hash(char value) => new string(value, 64);

    private sealed class TypedRecovery
    {
        internal TypedRecovery(ZonePlacementOutboxRuntime runtime, Provider provider,
            ZoneLifecycleAuthorityHandle authority, ZoneLifecycleRecoveryRegistrationIssuer issuer,
            ZoneLifecycleRecoveryRegistrationIssuer.Capability capability,
            ZoneLifecycleRecoveryRegistrationEcho registration, ZoneLifecycleRecoveryBootstrapOffer offer)
        {
            Runtime = runtime; Provider = provider; Authority = authority; Issuer = issuer;
            Capability = capability; Registration = registration; Offer = offer;
        }

        internal ZonePlacementOutboxRuntime Runtime { get; }
        internal Provider Provider { get; }
        internal ZoneLifecycleAuthorityHandle Authority { get; }
        internal ZoneLifecycleRecoveryRegistrationIssuer Issuer { get; }
        internal ZoneLifecycleRecoveryRegistrationIssuer.Capability Capability { get; }
        internal ZoneLifecycleRecoveryRegistrationEcho Registration { get; }
        internal ZoneLifecycleRecoveryBootstrapOffer Offer { get; }
    }

    private sealed class RefreshRecovery
    {
        internal RefreshRecovery(ZonePlacementOutboxRuntime runtime, Provider provider,
            ZoneLifecycleAuthorityHandle authority, ZoneLifecycleRecoveryBootstrapPrepared prepared,
            ZoneLifecycleRecoveryRegistrationIssuer.Capability capability,
            ZoneLifecycleRecoveryRegistrationEcho registration,
            ZoneLifecycleRecoveryClaimAcknowledgement claim,
            ZoneLifecycleRecoveryRequestKind requestKind,
            ZoneLifecycleRecoveryBootstrapOffer offer = null)
        {
            Runtime = runtime; Provider = provider; Authority = authority; Prepared = prepared;
            Capability = capability; Registration = registration; Claim = claim;
            RequestKind = requestKind; Offer = offer;
        }

        internal ZonePlacementOutboxRuntime Runtime { get; }
        internal Provider Provider { get; }
        internal ZoneLifecycleAuthorityHandle Authority { get; }
        internal ZoneLifecycleRecoveryBootstrapPrepared Prepared { get; }
        internal ZoneLifecycleRecoveryRegistrationIssuer.Capability Capability { get; }
        internal ZoneLifecycleRecoveryRegistrationEcho Registration { get; }
        internal ZoneLifecycleRecoveryClaimAcknowledgement Claim { get; }
        internal ZoneLifecycleRecoveryRequestKind RequestKind { get; }
        internal ZoneLifecycleRecoveryBootstrapOffer Offer { get; }
    }

    private ZoneLifecycleAuthoritySidecar Sidecar() => new ZoneLifecycleAuthoritySidecar(_directory, _c2.PlacementIdentity(), 1, ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(1));
    private string SidecarPath() { using var sidecar = Sidecar(); return sidecar.PathForTests; }
    private string OutboxPath() => new ZoneOutboxStorageLocator(_directory).GetPath(_identity);

    private void AdvanceToDrainIntent(ZonePlacementOutboxRuntime runtime, ZoneLifecycleAuthorityHandle authority)
    {
        ZoneLifecycleOutboxSnapshot open = new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        Persist(runtime, authority, Record(authority.Current, 2, ZoneLifecycleAuthorityPhase.CommitIntent, open));
        Persist(runtime, authority, Record(authority.Current, 3, ZoneLifecycleAuthorityPhase.Active, open,
            authority.Current.Correlations));
        Persist(runtime, authority, Record(authority.Current, 4, ZoneLifecycleAuthorityPhase.DrainIntent, open,
            new ZoneLifecycleCorrelations(authority.Current.Correlations.RecoveryId, retirementId: Id(40)),
            ZoneLifecycleOperationIntent.Close));
    }

    private void AdvanceToRetirementAccepted(ZonePlacementOutboxRuntime runtime, ZoneLifecycleAuthorityHandle authority)
    {
        ZoneLifecycleOutboxSnapshot sealedOutbox = new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Sealed, 0, 0, 0);
        Persist(runtime, authority, Record(authority.Current, 5, ZoneLifecycleAuthorityPhase.Draining, sealedOutbox));
        Persist(runtime, authority, Record(authority.Current, 6, ZoneLifecycleAuthorityPhase.DrainReady, sealedOutbox));
        Persist(runtime, authority, Record(authority.Current, 7, ZoneLifecycleAuthorityPhase.LifecycleIntent, sealedOutbox));
        Persist(runtime, authority, Record(authority.Current, 8, ZoneLifecycleAuthorityPhase.LifecycleRecorded, sealedOutbox));
        Persist(runtime, authority, Record(authority.Current, 9, ZoneLifecycleAuthorityPhase.RetirementAccepted, sealedOutbox));
    }

    private void AdvanceToConfirmed(ZonePlacementOutboxRuntime runtime, ZoneLifecycleAuthorityHandle authority,
        bool withRecoveryId)
    {
        ZoneLifecycleOutboxSnapshot open = new ZoneLifecycleOutboxSnapshot(_c2.PlacementIdentity(),
            ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        Persist(runtime, authority, Record(authority.Current, 2, ZoneLifecycleAuthorityPhase.CommitIntent, open));
        ZoneLifecycleCorrelations activeCorrelations = withRecoveryId ? new ZoneLifecycleCorrelations(recoveryId: Id(70)) : authority.Current.Correlations;
        Persist(runtime, authority, Record(authority.Current, 3, ZoneLifecycleAuthorityPhase.Active, open, activeCorrelations));
        Persist(runtime, authority, Record(authority.Current, 4, ZoneLifecycleAuthorityPhase.DrainIntent, open,
            new ZoneLifecycleCorrelations(authority.Current.Correlations.RecoveryId, retirementId: Id(40)),
            ZoneLifecycleOperationIntent.Close));
        Assert.That(runtime.RequestSeal(_identity.PlacementId), Is.True);
        DrainUntil(runtime, () => runtime.GetState(_identity.PlacementId) == ZonePlacementOutboxState.CloseEligible);
        AdvanceToRetirementAccepted(runtime, authority);
        var receipt = new ZoneLifecycleRetirementReceipt(Id(40), "Close", 0, Id(41));
        ZoneLifecycleAuthorityRecord current = authority.Current;
        Persist(runtime, authority, new ZoneLifecycleAuthorityRecord(10, current.Role,
            ZoneLifecycleAuthorityPhase.ReceiptReady, current.PermitPhase, current.OperationIntent,
            current.RecoveryAction, current.OriginalC2, current.OriginalLease, current.Outbox,
            current.Correlations, receipt, current.LatestPermit, current.Handoff));
        current = authority.Current;
        Persist(runtime, authority, new ZoneLifecycleAuthorityRecord(11, current.Role,
            ZoneLifecycleAuthorityPhase.Confirmed, current.PermitPhase, current.OperationIntent,
            current.RecoveryAction, current.OriginalC2, current.OriginalLease, current.Outbox,
            current.Correlations, current.Receipt, current.LatestPermit, current.Handoff));
    }

    private static ZoneLifecycleRecoveryClaimAcknowledgement Claim(ZoneLifecycleRecoveryBootstrapOffer offer,
        int mutation = 0, string gatewayInstanceId = null)
    {
        ZoneLifecycleAuthorityCheckpointProof checkpoint = offer.Checkpoint;
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(checkpoint.CurrentBytes, out ZoneLifecycleAuthorityRecord record), Is.True);
        string user = record.OriginalC2.UserId, recoveryId = record.Correlations.RecoveryId;
        string key = offer.OriginalAuthorityKey, originalHash = offer.OriginalAuthoritySha256;
        string gateway = gatewayInstanceId ?? offer.ExpectedGatewayInstanceId;
        long routing = 20, recoveryEpoch = 1, claimVersion = 1;
        long generation = checkpoint.CurrentGeneration; string sidecarHash = checkpoint.CurrentSha256;
        string phase = record.Phase.ToString(), permit = record.PermitPhase.ToString(), role = record.Role.ToString();
        string intent = record.OperationIntent.ToString(), action = record.RecoveryAction.ToString();
        string correlation = record.Correlations.TransferId.Length != 0 ? record.Correlations.TransferId : record.Correlations.RetirementId;
        string authority = new string('A', 43);
        switch (mutation)
        {
            case 1: user = "other-user"; break; case 2: recoveryId = Id(71); break;
            case 3: key = ZoneLifecycleRecoveryOriginalAuthorityKey.Prefix + new string('a', 64); break;
            case 4: originalHash = new string('b', 64); break; case 5: gateway = "other-gateway"; break;
            case 6: routing++; break; case 7: recoveryEpoch++; break; case 8: claimVersion++; break;
            case 9: generation++; break; case 10: sidecarHash = new string('c', 64); break;
            case 11: phase = phase == "Active" ? "DrainIntent" : "Active"; break;
            case 12: permit = permit == "None" ? "Granted" : "None"; break;
            case 13: role = role == "Main" ? "TransferPrepared" : "Main"; break;
            case 14: intent = intent == "None" ? "Close" : "None"; break;
            case 15: action = action == "None" ? "RecoveryClose" : "None"; break;
            case 16: correlation = correlation.Length == 0 ? Id(72) : Id(73); break;
            case 17: authority = new string('B', 43); break;
        }
        return new ZoneLifecycleRecoveryClaimAcknowledgement(user, recoveryId, key, originalHash, gateway,
            routing, recoveryEpoch, claimVersion, generation, sidecarHash, phase, permit, role, intent,
            action, correlation, authority);
    }

    private static ZoneLifecycleRecoveryClaimAcknowledgement Claim(ZoneLifecycleRecoveryBootstrapOffer offer,
        ZoneLifecycleRecoveryRequestSnapshot request, ZoneLifecycleRecoveryRegistrationEcho registration,
        long recoveryEpoch, long claimVersion)
    {
        ZoneLifecycleAuthorityCheckpointProof checkpoint = request.Checkpoint;
        Assert.That(ZoneLifecycleAuthorityCodec.TryDecode(checkpoint.CurrentBytes,
            out ZoneLifecycleAuthorityRecord record), Is.True);
        string correlation = record.Correlations.TransferId.Length != 0 ?
            record.Correlations.TransferId : record.Correlations.RetirementId;
        return new ZoneLifecycleRecoveryClaimAcknowledgement(record.OriginalC2.UserId, offer.RecoveryId,
            offer.OriginalAuthorityKey, offer.OriginalAuthoritySha256, registration.GatewayInstanceId,
            registration.RoutingOwnerFencingToken, recoveryEpoch, claimVersion,
            checkpoint.CurrentGeneration, checkpoint.CurrentSha256, record.Phase.ToString(),
            record.PermitPhase.ToString(), record.Role.ToString(), record.OperationIntent.ToString(),
            record.RecoveryAction.ToString(), correlation, new string('A', 43));
    }

    private ZonePlacementOutboxCompletionKind Acknowledge(ZonePlacementOutboxRuntime runtime,
        ZoneLifecycleRecoveryClaimAcknowledgement claim)
    {
        ZonePlacementOutboxCompletion completion = null;
        Assert.That(runtime.TryAcknowledgeRecoveryClaim(_identity.PlacementId, claim, c => completion = c), Is.True);
        DrainUntil(runtime, () => completion != null);
        return completion.Kind;
    }

    private static void Persist(ZonePlacementOutboxRuntime runtime, ZoneLifecycleAuthorityHandle authority,
        ZoneLifecycleAuthorityRecord next)
    {
        ZonePlacementOutboxCompletion completion = null;
        Assert.That(runtime.TryPersistLifecycleAuthority(next.OriginalC2.PlacementId, next, c => completion = c), Is.True);
        DrainUntil(runtime, () => completion != null);
        Assert.That(completion.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted));
        Assert.That(completion.Authority, Is.SameAs(authority));
    }

    private static ZoneLifecycleAuthorityRecord Record(ZoneLifecycleAuthorityRecord previous, long generation,
        ZoneLifecycleAuthorityPhase phase, ZoneLifecycleOutboxSnapshot outbox,
        ZoneLifecycleCorrelations correlations = null, ZoneLifecycleOperationIntent? intent = null)
        => new ZoneLifecycleAuthorityRecord(generation, previous.Role, phase, previous.PermitPhase,
            intent ?? previous.OperationIntent, previous.RecoveryAction, previous.OriginalC2, previous.OriginalLease,
            outbox, correlations ?? previous.Correlations, previous.Receipt, previous.LatestPermit, previous.Handoff);

    private static void DrainUntil(ZonePlacementOutboxRuntime runtime, Func<bool> ready)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ready() && DateTime.UtcNow < deadline) { runtime.DrainCompletions(); Thread.Sleep(5); }
        runtime.DrainCompletions(); Assert.That(ready(), Is.True, "timed out waiting for lifecycle runtime completion");
    }

    private static void Shutdown(ZonePlacementOutboxRuntime runtime)
    {
        runtime.RequestShutdown(); DrainUntil(runtime, () => runtime.ShutdownReady); runtime.CompleteShutdown();
    }

    private static string Id(int value) => new Guid(value, 0, 0, new byte[8]).ToString("D");
    private static string IdN(int value) => new Guid(value, 0, 0, new byte[8]).ToString("N");

    private sealed class Provider : IZoneOutboxOwnershipLeaseProvider, IZoneLifecycleAuthorityRuntimeWriteFaultProvider
    {
        internal bool Current = true; internal long Token = 1; internal int DisposeCount;
        internal bool ProofAvailable = true;
        internal string HolderId = IdN(89), RequestId = IdN(90);
        internal ZoneOutboxIdentity ProofIdentity;
        internal DateTime ExpiresUtc = DateTime.UtcNow.AddHours(1);
        internal int LastRefreshThreadId;
        internal Action<TimeSpan> BeforeRefresh;
        internal Action AfterRefresh;
        internal IZoneLifecycleAuthorityWriteFaultInjector LifecycleFaults;
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) => new Lease(identity, mode, this);
        public IZoneLifecycleAuthorityWriteFaultInjector GetLifecycleWriteFaultInjector(ZoneOutboxIdentity identity, ZonePlacementOpenMode mode) => LifecycleFaults;
    }

    private sealed class Lease : IZoneOutboxAuthoritativeLease
    {
        private readonly Provider _provider;
        internal Lease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, Provider provider) { Identity = identity; Mode = mode; _provider = provider; }
        public ZoneOutboxIdentity Identity { get; } public ZoneOutboxOwnershipMode Mode { get; }
        public long FencingToken => _provider.Token; public bool IsCurrent => _provider.Current;
        public bool TryRefreshAndCapture(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof)
        {
            _provider.LastRefreshThreadId = Thread.CurrentThread.ManagedThreadId;
            _provider.BeforeRefresh?.Invoke(minimumRemaining);
            proof = null;
            if (!_provider.Current || !_provider.ProofAvailable || _provider.ExpiresUtc - DateTime.UtcNow < minimumRemaining) return false;
            proof = new ZoneOutboxLeaseProof(_provider.ProofIdentity ?? Identity, Mode, _provider.Token, _provider.HolderId,
                _provider.RequestId, _provider.ExpiresUtc);
            _provider.AfterRefresh?.Invoke();
            return true;
        }
        public void Dispose() { _provider.DisposeCount++; }
    }

    private sealed class LifecycleCrash : IZoneLifecycleAuthorityWriteFaultInjector
    {
        private readonly int _boundary;
        internal LifecycleCrash(int boundary) { _boundary = boundary; }
        public void AfterFlush(int boundary) { if (boundary == _boundary) throw new IOException("injected lifecycle crash"); }
    }

    private sealed class LifecycleFence : IZoneLifecycleAuthorityWriteFaultInjector
    {
        private readonly int _boundary; private readonly Provider _provider;
        internal LifecycleFence(int boundary, Provider provider) { _boundary = boundary; _provider = provider; }
        public void AfterFlush(int boundary) { if (boundary == _boundary) _provider.Current = false; }
    }
}
