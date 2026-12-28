using System.Security.Cryptography;
using Seamless.LifecycleRecovery;
using Seamless.Progression;
using Seamless.ZoneProgress;

namespace GatewayServer;

internal sealed record GatewayLifecycleRecoveryZoneRegistration(
    object Peer, int NumericZoneId, string ZoneId, string ZoneName, long ZoneGeneration,
    string RegistrationReference, long ConnectionAttempt, long GatewayHostGeneration);

internal sealed record GatewayLifecycleRecoveryRoutingOwner(string GatewayInstanceId, long FencingToken);

internal sealed record GatewayLifecycleRecoveryFrozenBinding(
    GatewayLifecycleRecoveryRoutingOwner Owner, string RegistrationReference,
    long ConnectionAttempt, long GatewayHostGeneration);

internal interface IGatewayLifecycleRecoveryAuthoritySource
{
    bool TryCaptureCurrentRegistration(object peer, out GatewayLifecycleRecoveryZoneRegistration registration);
    bool IsCurrentRegistration(GatewayLifecycleRecoveryZoneRegistration registration);
    bool IsCurrentRecoveryLease(GatewayLifecycleRecoveryLease lease);
    bool TryAcquireRoutingOwner(string authSessionId, int numericZoneId, out GatewayLifecycleRecoveryRoutingOwner owner);
    bool IsCurrentRoutingOwner(string authSessionId, GatewayLifecycleRecoveryRoutingOwner owner);
}

internal sealed record GatewayLifecycleRecoveryLease(
    string HolderId, string RequestId, string ZoneId, long RuntimeGeneration, string UserId,
    long SessionEpoch, string PlacementId, string Mode, long FencingToken, long ExpiresUnixMilliseconds);

internal enum GatewayLifecycleRecoveryAuthorityVerification
{
    Verified,
    RetryCurrentAuthority,
    RejectedInvalid,
}

/// <summary>Creates Progress authority DTOs only from a live peer, registration, lease and routing-owner snapshot.</summary>
internal sealed class GatewayLifecycleRecoveryVerifiedAuthorityFactory
{
    private readonly IGatewayLifecycleRecoveryAuthoritySource _source;
    private readonly Func<DateTimeOffset> _utcNow;

    internal GatewayLifecycleRecoveryVerifiedAuthorityFactory(IGatewayLifecycleRecoveryAuthoritySource source,
        Func<DateTimeOffset>? utcNow = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    internal bool TryVerifyHello(object peer, ZoneLifecycleRecoveryBootstrapHello2Packet packet,
        out VerifiedPreparedAuthority? verified) =>
        VerifyHello(peer, packet, out verified) == GatewayLifecycleRecoveryAuthorityVerification.Verified;

    internal GatewayLifecycleRecoveryAuthorityVerification VerifyHello(object peer,
        ZoneLifecycleRecoveryBootstrapHello2Packet packet,out VerifiedPreparedAuthority? verified)
    {
        verified = null;
        GatewayLifecycleRecoveryAuthorityVerification prepared=VerifyPrepared(peer,packet,
            LifecycleRecoveryWirePacketKind.BootstrapHello,out Evidence? evidence);
        if(prepared!=GatewayLifecycleRecoveryAuthorityVerification.Verified)return prepared;
        if(!_source.TryAcquireRoutingOwner(evidence!.Current.OriginalC2.AuthSessionId,
               evidence.Registration.NumericZoneId,out GatewayLifecycleRecoveryRoutingOwner? owner))
            return GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority;
        if(!ValidOwner(owner)){ DiagnosticForTests?.Invoke("verify-hello:owner"); return GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid; }
        if(!_source.IsCurrentRoutingOwner(evidence.Current.OriginalC2.AuthSessionId,owner))
            return GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority;
        verified = new VerifiedPreparedAuthority(this, evidence, owner);
        return verified.IsCurrent?GatewayLifecycleRecoveryAuthorityVerification.Verified:
            GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority;
    }

    internal bool TryVerifyRecoveryOffer(object peer, ZoneLifecycleRecoveryOffer2Packet packet,
        out VerifiedBoundAuthority? verified) =>
        VerifyRecoveryOffer(peer,packet,out verified)==GatewayLifecycleRecoveryAuthorityVerification.Verified;

    internal GatewayLifecycleRecoveryAuthorityVerification VerifyRecoveryOffer(object peer,
        ZoneLifecycleRecoveryOffer2Packet packet,out VerifiedBoundAuthority? verified) =>
        VerifyBound(peer,packet,LifecycleRecoveryWirePacketKind.RecoveryOffer,out verified);

    internal bool TryVerifyClaimRecoveryOffer(object peer, ZoneLifecycleClaimRecoveryOffer2Packet packet,
        out VerifiedClaimAuthority? verified) =>
        VerifyClaimRecoveryOffer(peer,packet,out verified)==GatewayLifecycleRecoveryAuthorityVerification.Verified;

    internal GatewayLifecycleRecoveryAuthorityVerification VerifyClaimRecoveryOffer(object peer,
        ZoneLifecycleClaimRecoveryOffer2Packet packet,out VerifiedClaimAuthority? verified) =>
        VerifyClaim(peer,packet,LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer,out verified);

    /// <summary>A recovered event offer carries the current claim over the current record, like a claim recovery offer.</summary>
    internal GatewayLifecycleRecoveryAuthorityVerification VerifyRecoveredEventOffer(object peer,
        ZoneLifecycleRecoveredEventOffer2Packet packet,out VerifiedClaimAuthority? verified) =>
        VerifyClaim(peer,packet,LifecycleRecoveryWirePacketKind.RecoveredEventOffer,out verified);

    internal bool TryVerifyCheckpointRequest(object peer, ZoneLifecycleRecoveryCheckpointRequest2Packet packet,
        out VerifiedClaimAuthority? verified) =>
        VerifyCheckpointRequest(peer,packet,out verified)==GatewayLifecycleRecoveryAuthorityVerification.Verified;

    internal GatewayLifecycleRecoveryAuthorityVerification VerifyCheckpointRequest(object peer,
        ZoneLifecycleRecoveryCheckpointRequest2Packet packet,out VerifiedClaimAuthority? verified) =>
        VerifyClaim(peer,packet,LifecycleRecoveryWirePacketKind.CheckpointRequest,out verified);

    internal bool TryVerifyAuthorizedConsumer(VerifiedBoundAuthority authority,
        LifecycleRecoveryCurrentConsumerLookupResponse response,out VerifiedConsumerAuthority? verified)
    {
        verified=null;
        if(authority is null||response is null||response.Outcome!="Ok"||
           response.UserId!=authority.CurrentRecord.OriginalC2.UserId||
           response.RecoveryId!=authority.RecoveryId||
           response.OriginalAuthorityKey!=authority.OriginalAuthorityKey||
           response.SidecarGeneration!=authority.CurrentRecord.Generation||
           response.SidecarSha256!=Sha(authority.Evidence.CurrentBytes)||
           !ConsumerDescends(response.CurrentOrdinaryConsumer,authority.CurrentRecord.OriginalC2)||
           !OwnerCanAcquire(response.CurrentOrdinaryConsumer!,authority.Owner)||!authority.IsCurrent)return false;
        verified=new VerifiedConsumerAuthority(authority,CopyConsumer(response.CurrentOrdinaryConsumer!));
        return verified.IsCurrent;
    }

    /// <summary>Test-only observer of why prepared evidence was refused; production never subscribes.</summary>
    internal static Action<string>? DiagnosticForTests;

    private GatewayLifecycleRecoveryAuthorityVerification VerifyPrepared(object peer, LifecycleRecoveryPreparedEvidenceBody packet,
        LifecycleRecoveryWirePacketKind kind, out Evidence? evidence)
    {
        evidence = null;
        if(peer is null||!LifecycleRecoveryWireShape.TryValidate(packet,kind,
               ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes))
        { DiagnosticForTests?.Invoke("verify-prepared:"+kind+":shape"); return GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid; }
        if(!_source.TryCaptureCurrentRegistration(peer,out GatewayLifecycleRecoveryZoneRegistration? registration))
            return GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority;
        if(!ReferenceEquals(peer,registration.Peer))
        { DiagnosticForTests?.Invoke("verify-prepared:"+kind+":peer"); return GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid; }
        if(!TryDecodeEvidence(packet,out ZoneLifecycleAuthorityRecord? current,
                out ZoneLifecycleAuthorityRecord? previous,out byte[]? currentBytes,out byte[]? previousBytes))
        { DiagnosticForTests?.Invoke("verify-prepared:"+kind+":decode"); return GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid; }
        if(!OriginalBelongsToRegistration(current!.OriginalC2,registration))
        { DiagnosticForTests?.Invoke("verify-prepared:"+kind+":registration"); return GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid; }
        if(!TryLease(packet,current!,out GatewayLifecycleRecoveryLease? lease))
        { DiagnosticForTests?.Invoke("verify-prepared:"+kind+":lease"); return GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid; }
        if(!_source.IsCurrentRegistration(registration)||!_source.IsCurrentRecoveryLease(lease!))
            return GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority;
        evidence = new Evidence(registration, lease!, current!, previous, currentBytes!, previousBytes,
            packet.BootstrapAttemptId, packet.ProofRevision, packet.OwnerBindingRevision,
            packet.OriginalAuthorityKey, packet.OriginalAuthoritySha256);
        return GatewayLifecycleRecoveryAuthorityVerification.Verified;
    }

    private GatewayLifecycleRecoveryAuthorityVerification VerifyBound(object peer, LifecycleRecoveryBoundEvidenceBody packet,
        LifecycleRecoveryWirePacketKind kind, out VerifiedBoundAuthority? verified)
    {
        verified = null;
        GatewayLifecycleRecoveryAuthorityVerification prepared=VerifyPrepared(peer,packet,kind,out Evidence? evidence);
        if(prepared!=GatewayLifecycleRecoveryAuthorityVerification.Verified)return prepared;
        if(packet.RecoveryId!=evidence!.Current.Correlations.RecoveryId||packet.RecoveryId.Length==0)
            return GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid;
        GatewayLifecycleRecoveryRoutingOwner frozenOwner = new(packet.GatewayInstanceId,
            packet.RoutingOwnerFencingToken);
        var frozenBinding = new GatewayLifecycleRecoveryFrozenBinding(frozenOwner,
            packet.ZoneRegistrationReference, packet.ZoneConnectionAttempt, packet.GatewayHostGeneration);
        if(!ValidOwner(frozenOwner))return GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid;
        if(!_source.TryAcquireRoutingOwner(evidence.Current.OriginalC2.AuthSessionId,
               evidence.Registration.NumericZoneId,out GatewayLifecycleRecoveryRoutingOwner? currentOwner))
            return GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority;
        if(!ValidOwner(currentOwner))return GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid;
        if(!SameOrStrictlyNewer(frozenOwner,currentOwner!)||
           !_source.IsCurrentRoutingOwner(evidence.Current.OriginalC2.AuthSessionId,currentOwner!))
            return GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority;
        verified = new VerifiedBoundAuthority(this, evidence, currentOwner!, packet.RecoveryId, frozenBinding);
        return verified.IsCurrent?GatewayLifecycleRecoveryAuthorityVerification.Verified:
            GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority;
    }

    private GatewayLifecycleRecoveryAuthorityVerification VerifyClaim(object peer, LifecycleRecoveryClaimBody packet,
        LifecycleRecoveryWirePacketKind kind, out VerifiedClaimAuthority? verified)
    {
        verified = null;
        GatewayLifecycleRecoveryAuthorityVerification boundResult=VerifyBound(peer,packet,kind,out VerifiedBoundAuthority? bound);
        if(boundResult!=GatewayLifecycleRecoveryAuthorityVerification.Verified)return boundResult;
        if(!TryClaim(packet,bound!,kind,out LifecycleRecoveryClaimLease? claim))
            return GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid;
        verified = new VerifiedClaimAuthority(this, bound!.Evidence, bound.Owner, bound.RecoveryId,
            bound.FrozenBinding, claim!);
        return verified.IsCurrent?GatewayLifecycleRecoveryAuthorityVerification.Verified:
            GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority;
    }

    private bool IsCurrent(Evidence evidence, GatewayLifecycleRecoveryRoutingOwner owner) =>
        _source.IsCurrentRegistration(evidence.Registration) &&
        _source.IsCurrentRecoveryLease(evidence.Lease) &&
        evidence.Lease.ExpiresUnixMilliseconds > _utcNow().ToUnixTimeMilliseconds() &&
        _source.IsCurrentRoutingOwner(evidence.Current.OriginalC2.AuthSessionId, owner);

    private static bool TryDecodeEvidence(LifecycleRecoveryPreparedEvidenceBody packet,
        out ZoneLifecycleAuthorityRecord? current, out ZoneLifecycleAuthorityRecord? previous,
        out byte[]? currentBytes, out byte[]? previousBytes)
    {
        current = previous = null; currentBytes = previousBytes = null;
        try { currentBytes = Convert.FromBase64String(packet.CurrentAuthorityBase64); }
        catch (FormatException) { return false; }
        if (!Canonical(currentBytes, packet.CurrentAuthorityGeneration, packet.CurrentAuthoritySha256, out current) ||
            current!.OriginalC2.ZoneId != packet.ZoneId || current.OriginalC2.ZoneName != packet.ZoneName ||
            current.OriginalC2.ZoneGeneration != packet.ZoneGeneration ||
            current.OriginalC2.UserId != packet.RecoveryLeaseUserId ||
            current.OriginalC2.SessionEpoch != packet.RecoveryLeaseSessionEpoch ||
            current.OriginalC2.PlacementId != packet.RecoveryLeasePlacementId ||
            current.Outbox.Identity.ZoneId != packet.OutboxZoneId ||
            current.Outbox.Identity.ZoneGeneration != packet.OutboxRuntimeGeneration ||
            current.Outbox.Identity.UserId != packet.OutboxUserId ||
            current.Outbox.Identity.SessionEpoch != packet.OutboxSessionEpoch ||
            current.Outbox.Identity.PlacementId != packet.OutboxPlacementId ||
            (int)current.Outbox.SealState != packet.OutboxSealState ||
            current.Outbox.LastIssuedSequence != packet.OutboxLastIssuedSequence ||
            current.Outbox.LastAcknowledgedSequence != packet.OutboxLastAcknowledgedSequence ||
            current.Outbox.FinalSequence != packet.OutboxFinalSequence ||
            LifecycleRecoveryOriginalAuthorityKey.Compute(current.OriginalC2) != packet.OriginalAuthorityKey ||
            LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(current.OriginalC2) != packet.OriginalAuthoritySha256)
            return false;
        if (!packet.HasPreviousAuthority) return true;
        try { previousBytes = Convert.FromBase64String(packet.PreviousAuthorityBase64); }
        catch (FormatException) { return false; }
        return Canonical(previousBytes, packet.PreviousAuthorityGeneration, packet.PreviousAuthoritySha256, out previous) &&
            ZoneLifecycleAuthorityValidator.IsLegalDescendant(previous!, current);
    }

    private static bool Canonical(byte[] bytes, long generation, string hash,
        out ZoneLifecycleAuthorityRecord? record)
    {
        record = null;
        return ZoneLifecycleAuthorityCodec.TryDecode(bytes, out record) && record.Generation == generation &&
            bytes.AsSpan().SequenceEqual(ZoneLifecycleAuthorityCodec.Encode(record)) && Sha(bytes) == hash;
    }

    private static bool TryLease(LifecycleRecoveryEvidenceEchoBody packet, ZoneLifecycleAuthorityRecord record,
        out GatewayLifecycleRecoveryLease? lease)
    {
        lease = new(packet.RecoveryLeaseHolderId, packet.RecoveryLeaseRequestId, packet.RecoveryLeaseZoneId,
            packet.RecoveryLeaseRuntimeGeneration, packet.RecoveryLeaseUserId, packet.RecoveryLeaseSessionEpoch,
            packet.RecoveryLeasePlacementId, packet.RecoveryLeaseMode, packet.RecoveryLeaseFencingToken,
            packet.RecoveryLeaseExpiresUnixMilliseconds);
        return lease.Mode == "Recovery" && lease.ZoneId == record.OriginalC2.ZoneId &&
            lease.RuntimeGeneration == record.Outbox.Identity.ZoneGeneration &&
            lease.UserId == record.OriginalC2.UserId &&
            lease.SessionEpoch == record.OriginalC2.SessionEpoch && lease.PlacementId == record.OriginalC2.PlacementId;
    }

    private static bool TryClaim(LifecycleRecoveryClaimBody packet, VerifiedBoundAuthority bound,
        LifecycleRecoveryWirePacketKind kind, out LifecycleRecoveryClaimLease? claim)
    {
        claim = new LifecycleRecoveryClaimLease
        {
            UserId = packet.ClaimUserId, RecoveryId = packet.ClaimRecoveryId,
            OriginalAuthorityKey = packet.ClaimOriginalAuthorityKey,
            OriginalAuthoritySha256 = packet.ClaimOriginalAuthoritySha256,
            GatewayInstanceId = packet.ClaimGatewayInstanceId,
            RoutingOwnerFencingToken = packet.ClaimRoutingOwnerFencingToken,
            RecoveryEpoch = packet.ClaimRecoveryEpoch, ClaimVersion = packet.ClaimVersion,
            SidecarGeneration = packet.ClaimSidecarGeneration, SidecarSha256 = packet.ClaimSidecarSha256,
            MainPhase = packet.ClaimMainPhase, PermitPhase = packet.ClaimPermitPhase,
            RecoveryRole = packet.ClaimRecoveryRole, OperationIntent = packet.ClaimOperationIntent,
            RecoveryAction = packet.ClaimRecoveryAction, CorrelationId = packet.ClaimCorrelationId,
            Authority = packet.ClaimAuthority,
        };
        ZoneLifecycleAuthorityRecord? record = kind is LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer or LifecycleRecoveryWirePacketKind.RecoveredEventOffer
            ? bound.CurrentRecord
            : kind == LifecycleRecoveryWirePacketKind.CheckpointRequest ? bound.PreviousRecord : null;
        byte[]? bytes = kind is LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer or LifecycleRecoveryWirePacketKind.RecoveredEventOffer
            ? bound.CurrentBytes
            : kind == LifecycleRecoveryWirePacketKind.CheckpointRequest ? bound.PreviousBytes : null;
        return record is not null && bytes is not null && ClaimMatchesRecord(claim, record, bytes) &&
            claim.RecoveryId == bound.RecoveryId && claim.OriginalAuthorityKey == bound.OriginalAuthorityKey &&
            claim.OriginalAuthoritySha256 == bound.OriginalAuthoritySha256 &&
            claim.GatewayInstanceId == bound.FrozenOwner.GatewayInstanceId &&
            claim.RoutingOwnerFencingToken == bound.FrozenOwner.FencingToken;
    }

    private static bool ClaimMatchesRecord(LifecycleRecoveryClaimLease claim,
        ZoneLifecycleAuthorityRecord record, byte[] bytes) =>
        claim.UserId == record.OriginalC2.UserId && claim.RecoveryId == record.Correlations.RecoveryId &&
        claim.OriginalAuthorityKey == LifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2) &&
        claim.OriginalAuthoritySha256 == LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(record.OriginalC2) &&
        claim.SidecarGeneration == record.Generation && claim.SidecarSha256 == Sha(bytes) &&
        claim.MainPhase == record.Phase.ToString() && claim.PermitPhase == record.PermitPhase.ToString() &&
        claim.RecoveryRole == record.Role.ToString() && claim.OperationIntent == record.OperationIntent.ToString() &&
        claim.RecoveryAction == record.RecoveryAction.ToString() &&
        claim.CorrelationId == (record.Correlations.TransferId.Length != 0
            ? record.Correlations.TransferId
            : record.Correlations.RetirementId);

    private static bool OriginalBelongsToRegistration(ZoneLifecycleFullC2 original,
        GatewayLifecycleRecoveryZoneRegistration registration) =>
        original.ZoneId == registration.ZoneId && original.ZoneName == registration.ZoneName &&
        original.ZoneGeneration > 0 && original.ZoneGeneration <= registration.ZoneGeneration;

    private static bool ValidOwner(GatewayLifecycleRecoveryRoutingOwner? owner) =>
        owner is not null && !string.IsNullOrWhiteSpace(owner.GatewayInstanceId) && owner.FencingToken > 0;
    private static bool SameOrStrictlyNewer(GatewayLifecycleRecoveryRoutingOwner frozen,
        GatewayLifecycleRecoveryRoutingOwner current) =>
        frozen == current || current.FencingToken > frozen.FencingToken;
    private static bool ConsumerDescends(LifecycleRecoveryConsumerTuple? consumer,ZoneLifecycleFullC2 original)=>
        consumer is not null&&consumer.SessionEpoch==original.SessionEpoch&&consumer.AuthSessionId==original.AuthSessionId&&
        consumer.ConsumerEpoch>0&&consumer.RoutingOwnerFencingToken>0&&!string.IsNullOrWhiteSpace(consumer.ConsumerClaimId)&&
        !string.IsNullOrWhiteSpace(consumer.GatewayInstanceId)&&
        (consumer.ConsumerEpoch>original.ConsumerEpoch||consumer.ConsumerEpoch==original.ConsumerEpoch&&
         consumer.ConsumerClaimId==original.ConsumerClaimId&&consumer.GatewayInstanceId==original.GatewayInstanceId&&
         consumer.RoutingOwnerFencingToken==original.RoutingOwnerFencingToken);
    private static bool OwnerCanAcquire(LifecycleRecoveryConsumerTuple consumer,GatewayLifecycleRecoveryRoutingOwner owner)=>
        owner.FencingToken>consumer.RoutingOwnerFencingToken||
        owner.FencingToken==consumer.RoutingOwnerFencingToken&&owner.GatewayInstanceId==consumer.GatewayInstanceId;
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal sealed class Evidence
    {
        private readonly byte[] _currentBytes;
        private readonly byte[]? _previousBytes;
        internal Evidence(GatewayLifecycleRecoveryZoneRegistration registration,
            GatewayLifecycleRecoveryLease lease,ZoneLifecycleAuthorityRecord current,
            ZoneLifecycleAuthorityRecord? previous,byte[] currentBytes,byte[]? previousBytes,
            string attemptId,long proofRevision,long ownerBindingRevision,
            string originalAuthorityKey,string originalAuthoritySha256)
        {
            Registration=registration;Lease=lease;Current=current;Previous=previous;
            _currentBytes=currentBytes.ToArray();_previousBytes=previousBytes?.ToArray();
            AttemptId=attemptId;ProofRevision=proofRevision;OwnerBindingRevision=ownerBindingRevision;
            OriginalAuthorityKey=originalAuthorityKey;OriginalAuthoritySha256=originalAuthoritySha256;
        }
        internal GatewayLifecycleRecoveryZoneRegistration Registration { get; }
        internal GatewayLifecycleRecoveryLease Lease { get; }
        internal ZoneLifecycleAuthorityRecord Current { get; }
        internal ZoneLifecycleAuthorityRecord? Previous { get; }
        internal byte[] CurrentBytes=>_currentBytes.ToArray();
        internal byte[]? PreviousBytes=>_previousBytes?.ToArray();
        internal string AttemptId { get; }
        internal long ProofRevision { get; }
        internal long OwnerBindingRevision { get; }
        internal string OriginalAuthorityKey { get; }
        internal string OriginalAuthoritySha256 { get; }
    }

    internal class VerifiedBoundAuthority
    {
        private readonly GatewayLifecycleRecoveryVerifiedAuthorityFactory _factory;
        internal VerifiedBoundAuthority(GatewayLifecycleRecoveryVerifiedAuthorityFactory factory,
            Evidence evidence, GatewayLifecycleRecoveryRoutingOwner owner, string recoveryId,
            GatewayLifecycleRecoveryFrozenBinding? frozenBinding = null)
        {
            _factory = factory; Evidence = evidence; Owner = owner; RecoveryId = recoveryId;
            FrozenBinding = frozenBinding ?? new GatewayLifecycleRecoveryFrozenBinding(owner,
                evidence.Registration.RegistrationReference, evidence.Registration.ConnectionAttempt,
                evidence.Registration.GatewayHostGeneration);
        }
        internal Evidence Evidence { get; }
        internal GatewayLifecycleRecoveryRoutingOwner Owner { get; }
        internal GatewayLifecycleRecoveryFrozenBinding FrozenBinding { get; }
        internal GatewayLifecycleRecoveryRoutingOwner FrozenOwner => FrozenBinding.Owner;
        internal bool OwnerChanged => Owner != FrozenOwner;
        internal string RecoveryId { get; }
        internal string AttemptId => Evidence.AttemptId;
        internal long ProofRevision => Evidence.ProofRevision;
        internal long OwnerBindingRevision => Evidence.OwnerBindingRevision;
        internal string OriginalAuthorityKey => Evidence.OriginalAuthorityKey;
        internal string OriginalAuthoritySha256 => Evidence.OriginalAuthoritySha256;
        internal ZoneLifecycleAuthorityRecord CurrentRecord => Evidence.Current;
        internal ZoneLifecycleAuthorityRecord? PreviousRecord => Evidence.Previous;
        internal byte[] CurrentBytes => Evidence.CurrentBytes.ToArray();
        internal byte[]? PreviousBytes => Evidence.PreviousBytes?.ToArray();
        internal GatewayLifecycleRecoveryZoneRegistration Registration => Evidence.Registration;
        internal GatewayLifecycleRecoveryLease Lease => Evidence.Lease;
        internal bool IsCurrent => _factory.IsCurrent(Evidence, Owner);
        internal LifecycleRecoveryCurrentAuthority CurrentAuthority() => new()
        {
            GatewayInstanceId = Owner.GatewayInstanceId, RoutingOwnerFencingToken = Owner.FencingToken,
            ZoneRegistrationValidated = true, RecoveryLeaseValidated = true, RedisOwnershipValidated = true,
        };
        internal LifecycleRecoveryTransportEvidence TransportEvidence() => new()
        {
            GatewayInstanceId = Owner.GatewayInstanceId, RoutingOwnerFencingToken = Owner.FencingToken,
            ZoneRegistrationReference = Evidence.Registration.RegistrationReference,
            ZoneConnectionAttempt = Evidence.Registration.ConnectionAttempt,
            ZoneId = Evidence.Registration.ZoneId, ZoneName = Evidence.Registration.ZoneName,
            ZoneGeneration = Evidence.Registration.ZoneGeneration,
            GatewayHostGeneration = Evidence.Registration.GatewayHostGeneration,
            RecoveryLeaseHolderId = Evidence.Lease.HolderId, RecoveryLeaseRequestId = Evidence.Lease.RequestId,
            RecoveryLeaseZoneId = Evidence.Lease.ZoneId,
            RecoveryLeaseRuntimeGeneration = Evidence.Lease.RuntimeGeneration,
            RecoveryLeaseUserId = Evidence.Lease.UserId, RecoveryLeaseSessionEpoch = Evidence.Lease.SessionEpoch,
            RecoveryLeasePlacementId = Evidence.Lease.PlacementId, RecoveryLeaseMode = Evidence.Lease.Mode,
            RecoveryLeaseFencingToken = Evidence.Lease.FencingToken,
            RecoveryLeaseExpiresUnixMilliseconds = Evidence.Lease.ExpiresUnixMilliseconds,
            CurrentPeerValidated = true, CurrentZoneRegistrationValidated = true,
            CurrentRecoveryLeaseValidated = true,
        };
        internal void CopyEvidenceEchoTo(LifecycleRecoveryEvidenceEchoBody value)
        {
            value.ProtocolVersion=LifecycleRecoveryWireShape.ProtocolVersion;value.BootstrapAttemptId=AttemptId;
            value.ProofRevision=ProofRevision;value.OwnerBindingRevision=OwnerBindingRevision;
            value.OriginalAuthorityKey=OriginalAuthorityKey;value.OriginalAuthoritySha256=OriginalAuthoritySha256;
            value.ZoneId=CurrentRecord.OriginalC2.ZoneId;value.ZoneName=CurrentRecord.OriginalC2.ZoneName;
            value.ZoneGeneration=CurrentRecord.OriginalC2.ZoneGeneration;
            value.RecoveryLeaseHolderId=Lease.HolderId;value.RecoveryLeaseRequestId=Lease.RequestId;
            value.RecoveryLeaseZoneId=Lease.ZoneId;value.RecoveryLeaseRuntimeGeneration=Lease.RuntimeGeneration;
            value.RecoveryLeaseUserId=Lease.UserId;value.RecoveryLeaseSessionEpoch=Lease.SessionEpoch;
            value.RecoveryLeasePlacementId=Lease.PlacementId;value.RecoveryLeaseMode=Lease.Mode;
            value.RecoveryLeaseFencingToken=Lease.FencingToken;value.RecoveryLeaseExpiresUnixMilliseconds=Lease.ExpiresUnixMilliseconds;
            value.CurrentAuthorityGeneration=CurrentRecord.Generation;value.CurrentAuthoritySha256=Sha(Evidence.CurrentBytes);
            value.HasPreviousAuthority=PreviousRecord is not null;value.PreviousAuthorityGeneration=PreviousRecord?.Generation??0;
            value.PreviousAuthoritySha256=Evidence.PreviousBytes is null?string.Empty:Sha(Evidence.PreviousBytes);
            value.OutboxZoneId=CurrentRecord.Outbox.Identity.ZoneId;value.OutboxRuntimeGeneration=CurrentRecord.Outbox.Identity.ZoneGeneration;
            value.OutboxUserId=CurrentRecord.Outbox.Identity.UserId;value.OutboxSessionEpoch=CurrentRecord.Outbox.Identity.SessionEpoch;
            value.OutboxPlacementId=CurrentRecord.Outbox.Identity.PlacementId;value.OutboxSealState=(int)CurrentRecord.Outbox.SealState;
            value.OutboxLastIssuedSequence=CurrentRecord.Outbox.LastIssuedSequence;
            value.OutboxLastAcknowledgedSequence=CurrentRecord.Outbox.LastAcknowledgedSequence;
            value.OutboxFinalSequence=CurrentRecord.Outbox.FinalSequence;
        }
    }

    internal sealed class VerifiedPreparedAuthority : VerifiedBoundAuthority
    {
        internal VerifiedPreparedAuthority(GatewayLifecycleRecoveryVerifiedAuthorityFactory factory, Evidence evidence,
            GatewayLifecycleRecoveryRoutingOwner owner) : base(factory, evidence, owner, string.Empty) { }
    }

    internal sealed class VerifiedClaimAuthority : VerifiedBoundAuthority
    {
        internal VerifiedClaimAuthority(GatewayLifecycleRecoveryVerifiedAuthorityFactory factory, Evidence evidence,
            GatewayLifecycleRecoveryRoutingOwner owner, string recoveryId,
            GatewayLifecycleRecoveryFrozenBinding frozenBinding, LifecycleRecoveryClaimLease claim)
            : base(factory, evidence, owner, recoveryId, frozenBinding) => Claim = CopyClaim(claim);
        internal LifecycleRecoveryClaimLease Claim { get; }
    }

    internal sealed class VerifiedConsumerAuthority
    {
        private readonly VerifiedBoundAuthority _authority;
        private readonly LifecycleRecoveryConsumerTuple _consumer;
        internal VerifiedConsumerAuthority(VerifiedBoundAuthority authority,LifecycleRecoveryConsumerTuple consumer)
        {_authority=authority;_consumer=consumer;}
        internal bool IsCurrent=>_authority.IsCurrent;
        internal LifecycleRecoveryConsumerTuple CopyConsumer()=>GatewayLifecycleRecoveryVerifiedAuthorityFactory.CopyConsumer(_consumer);
    }

    private static LifecycleRecoveryClaimLease CopyClaim(LifecycleRecoveryClaimLease c) => new()
    {
        UserId=c.UserId,RecoveryId=c.RecoveryId,OriginalAuthorityKey=c.OriginalAuthorityKey,
        OriginalAuthoritySha256=c.OriginalAuthoritySha256,GatewayInstanceId=c.GatewayInstanceId,
        RoutingOwnerFencingToken=c.RoutingOwnerFencingToken,RecoveryEpoch=c.RecoveryEpoch,ClaimVersion=c.ClaimVersion,
        SidecarGeneration=c.SidecarGeneration,SidecarSha256=c.SidecarSha256,MainPhase=c.MainPhase,
        PermitPhase=c.PermitPhase,RecoveryRole=c.RecoveryRole,OperationIntent=c.OperationIntent,
        RecoveryAction=c.RecoveryAction,CorrelationId=c.CorrelationId,Authority=c.Authority,
    };
    private static LifecycleRecoveryConsumerTuple CopyConsumer(LifecycleRecoveryConsumerTuple c)=>new()
    {SessionEpoch=c.SessionEpoch,AuthSessionId=c.AuthSessionId,ConsumerEpoch=c.ConsumerEpoch,
        ConsumerClaimId=c.ConsumerClaimId,GatewayInstanceId=c.GatewayInstanceId,
        RoutingOwnerFencingToken=c.RoutingOwnerFencingToken};
}
