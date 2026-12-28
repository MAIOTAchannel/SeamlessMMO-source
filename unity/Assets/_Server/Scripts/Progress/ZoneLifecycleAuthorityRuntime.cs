using System;
using System.Text;

namespace Seamless.ZoneProgress
{
    internal enum ZoneLifecycleRecoveryRequestKind
    {
        BootstrapHello,
        RecoveryOffer,
        ClaimRecoveryOffer,
        CheckpointRequest,
        /// <summary>Side channel of a claimed placement: one unacknowledged saved event offered for recovered replay.</summary>
        RecoveredEventOffer,
    }

    internal enum ZoneLifecycleRecoveryClaimAckKind
    {
        Create,
        PreClaimRebind,
        Located,
        ClaimedSameOwnerRebind,
        Takeover,
        LocatedKnown,
        Checkpoint,
    }

    /// <summary>The accepted live registration fields frozen by the future authenticated Host boundary.</summary>
    internal sealed class ZoneLifecycleRecoveryRegistrationEcho
    {
        internal ZoneLifecycleRecoveryRegistrationEcho(string gatewayInstanceId, long routingOwnerFencingToken,
            string zoneRegistrationReference, long zoneConnectionAttempt, long gatewayHostGeneration)
        {
            GatewayInstanceId = ZoneLifecycleRecoveryOwnerValue.GatewayInstanceId(gatewayInstanceId, nameof(gatewayInstanceId));
            RoutingOwnerFencingToken = Positive(routingOwnerFencingToken, nameof(routingOwnerFencingToken));
            ZoneRegistrationReference = ZoneLifecycleAuthorityValue.Guid(zoneRegistrationReference, nameof(zoneRegistrationReference));
            ZoneConnectionAttempt = Positive(zoneConnectionAttempt, nameof(zoneConnectionAttempt));
            GatewayHostGeneration = Positive(gatewayHostGeneration, nameof(gatewayHostGeneration));
        }

        internal string GatewayInstanceId { get; }
        internal long RoutingOwnerFencingToken { get; }
        internal string ZoneRegistrationReference { get; }
        internal long ZoneConnectionAttempt { get; }
        internal long GatewayHostGeneration { get; }

        internal bool EqualsExact(ZoneLifecycleRecoveryRegistrationEcho other) => other != null &&
            GatewayInstanceId == other.GatewayInstanceId && RoutingOwnerFencingToken == other.RoutingOwnerFencingToken &&
            ZoneRegistrationReference == other.ZoneRegistrationReference && ZoneConnectionAttempt == other.ZoneConnectionAttempt &&
            GatewayHostGeneration == other.GatewayHostGeneration;

        private static long Positive(long value, string name)
        {
            if (value <= 0) throw new ArgumentOutOfRangeException(name);
            return value;
        }
    }

    internal static class ZoneLifecycleRecoveryOwnerValue
    {
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static string GatewayInstanceId(string value, string name)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 128)
                throw new ArgumentException("Current recovery Gateway is invalid.", name);
            try
            {
                if (StrictUtf8.GetByteCount(value) > 512)
                    throw new ArgumentException("Current recovery Gateway is invalid.", name);
            }
            catch (EncoderFallbackException)
            {
                throw new ArgumentException("Current recovery Gateway is invalid.", name);
            }
            return value;
        }
    }

    internal sealed class ZoneLifecycleAuthorizedOpenRequest
    {
        internal ZoneLifecycleAuthorizedOpenRequest(ZoneLifecycleFullC2 originalC2, string authorityRoot,
            int maximumAuthorities, long authorityDiskBudgetBytes, ZoneLifecycleAuthorityRole role = ZoneLifecycleAuthorityRole.Main,
            ZoneLifecycleSignedHandoff handoff = null)
        {
            OriginalC2 = originalC2?.Copy() ?? throw new ArgumentNullException(nameof(originalC2));
            if (string.IsNullOrWhiteSpace(authorityRoot) || maximumAuthorities <= 0 || authorityDiskBudgetBytes <= 0)
                throw new ArgumentException("Lifecycle authority storage is incomplete.");
            bool initial = OriginalC2.AdmissionPurpose == "Initial" && role == ZoneLifecycleAuthorityRole.Main && handoff == null;
            bool transfer = OriginalC2.AdmissionPurpose == "Transfer" && role == ZoneLifecycleAuthorityRole.TransferPrepared &&
                handoff != null && handoff.Destination.Equals(OriginalC2);
            if (!initial && !transfer)
                throw new ArgumentException("Lifecycle authority role and handoff disagree.");
            AuthorityRoot = authorityRoot; MaximumAuthorities = maximumAuthorities;
            AuthorityDiskBudgetBytes = authorityDiskBudgetBytes; Role = role; Handoff = handoff?.Copy();
        }

        internal ZoneLifecycleFullC2 OriginalC2 { get; }
        internal string AuthorityRoot { get; }
        internal int MaximumAuthorities { get; }
        internal long AuthorityDiskBudgetBytes { get; }
        internal ZoneLifecycleAuthorityRole Role { get; }
        internal ZoneLifecycleSignedHandoff Handoff { get; }
    }

    internal sealed class ZoneLifecycleRecoveryOpenRequest
    {
        internal ZoneLifecycleRecoveryOpenRequest(ZoneLifecycleFullC2 expectedOriginalC2, string authorityRoot,
            int maximumAuthorities, long authorityDiskBudgetBytes, long databaseCheckpointGeneration,
            string databaseCheckpointSha256)
        {
            ExpectedOriginalC2 = expectedOriginalC2?.Copy() ?? throw new ArgumentNullException(nameof(expectedOriginalC2));
            if (string.IsNullOrWhiteSpace(authorityRoot) || maximumAuthorities <= 0 || authorityDiskBudgetBytes <= 0 || databaseCheckpointGeneration <= 0)
                throw new ArgumentException("Lifecycle recovery authority storage or checkpoint is incomplete.");
            AuthorityRoot = authorityRoot; MaximumAuthorities = maximumAuthorities;
            AuthorityDiskBudgetBytes = authorityDiskBudgetBytes; DatabaseCheckpointGeneration = databaseCheckpointGeneration;
            DatabaseCheckpointSha256 = ZoneLifecycleAuthorityValue.Hash(databaseCheckpointSha256, false, nameof(databaseCheckpointSha256));
        }

        internal ZoneLifecycleFullC2 ExpectedOriginalC2 { get; }
        internal string AuthorityRoot { get; }
        internal int MaximumAuthorities { get; }
        internal long AuthorityDiskBudgetBytes { get; }
        internal long DatabaseCheckpointGeneration { get; }
        internal string DatabaseCheckpointSha256 { get; }
    }

    /// <summary>Storage-only bootstrap input. It carries neither a recovery owner nor an ID factory.</summary>
    internal sealed class ZoneLifecycleRecoveryBootstrapPrepareRequest
    {
        private readonly Func<DateTime> _utcNow;

        internal ZoneLifecycleRecoveryBootstrapPrepareRequest(ZoneLifecycleFullC2 expectedOriginalC2,
            string authorityRoot, int maximumAuthorities, long authorityDiskBudgetBytes,
            Func<DateTime> utcNow = null)
        {
            ExpectedOriginalC2 = expectedOriginalC2?.Copy() ?? throw new ArgumentNullException(nameof(expectedOriginalC2));
            if (string.IsNullOrWhiteSpace(authorityRoot) || maximumAuthorities <= 0 || authorityDiskBudgetBytes <= 0)
                throw new ArgumentException("Lifecycle recovery bootstrap storage is incomplete.");
            AuthorityRoot = authorityRoot; MaximumAuthorities = maximumAuthorities;
            AuthorityDiskBudgetBytes = authorityDiskBudgetBytes;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        internal ZoneLifecycleFullC2 ExpectedOriginalC2 { get; }
        internal string AuthorityRoot { get; }
        internal int MaximumAuthorities { get; }
        internal long AuthorityDiskBudgetBytes { get; }
        internal DateTime UtcNow()
        {
            DateTime value = _utcNow();
            if (value.Kind != DateTimeKind.Utc) throw new InvalidOperationException("Recovery bootstrap clock must return UTC.");
            return value;
        }
    }

    /// <summary>Owner authority supplied only after storage preparation has completed.</summary>
    internal sealed class ZoneLifecycleRecoveryBootstrapOwnerBinding
    {
        private readonly Func<string> _recoveryIdFactory;

        internal ZoneLifecycleRecoveryBootstrapOwnerBinding(ZoneLifecycleFullC2 expectedOriginalC2,
            string expectedGatewayInstanceId, long expectedRoutingOwnerFencingToken,
            Func<string> recoveryIdFactory = null)
        {
            ExpectedOriginalC2 = expectedOriginalC2?.Copy() ?? throw new ArgumentNullException(nameof(expectedOriginalC2));
            ExpectedGatewayInstanceId = ZoneLifecycleRecoveryOwnerValue.GatewayInstanceId(
                expectedGatewayInstanceId, nameof(expectedGatewayInstanceId));
            if (expectedRoutingOwnerFencingToken <= 0)
                throw new ArgumentOutOfRangeException(nameof(expectedRoutingOwnerFencingToken));
            ExpectedRoutingOwnerFencingToken = expectedRoutingOwnerFencingToken;
            _recoveryIdFactory = recoveryIdFactory ?? (() => Guid.NewGuid().ToString("D"));
        }

        internal ZoneLifecycleFullC2 ExpectedOriginalC2 { get; }
        internal string ExpectedGatewayInstanceId { get; }
        internal long ExpectedRoutingOwnerFencingToken { get; }
        internal string CreateRecoveryId() => ZoneLifecycleAuthorityValue.Guid(
            _recoveryIdFactory() ?? string.Empty, "recoveryId");
    }

    /// <summary>
    /// Backwards-compatible owner-known bootstrap input. The runtime composes its storage-only
    /// preparation and owner-bound entry on the same worker before reporting OpenSucceeded.
    /// </summary>
    internal sealed class ZoneLifecycleRecoveryBootstrapOpenRequest
    {
        internal ZoneLifecycleRecoveryBootstrapOpenRequest(ZoneLifecycleFullC2 expectedOriginalC2,
            string authorityRoot, int maximumAuthorities, long authorityDiskBudgetBytes,
            string expectedGatewayInstanceId, long expectedRoutingOwnerFencingToken,
            Func<string> recoveryIdFactory = null, Func<DateTime> utcNow = null)
        {
            Prepare = new ZoneLifecycleRecoveryBootstrapPrepareRequest(expectedOriginalC2, authorityRoot,
                maximumAuthorities, authorityDiskBudgetBytes, utcNow);
            Owner = new ZoneLifecycleRecoveryBootstrapOwnerBinding(expectedOriginalC2,
                expectedGatewayInstanceId, expectedRoutingOwnerFencingToken, recoveryIdFactory);
        }

        internal ZoneLifecycleRecoveryBootstrapPrepareRequest Prepare { get; }
        internal ZoneLifecycleRecoveryBootstrapOwnerBinding Owner { get; }
        internal ZoneLifecycleFullC2 ExpectedOriginalC2 => Prepare.ExpectedOriginalC2;
        internal string AuthorityRoot => Prepare.AuthorityRoot;
        internal int MaximumAuthorities => Prepare.MaximumAuthorities;
        internal long AuthorityDiskBudgetBytes => Prepare.AuthorityDiskBudgetBytes;
        internal string ExpectedGatewayInstanceId => Owner.ExpectedGatewayInstanceId;
        internal long ExpectedRoutingOwnerFencingToken => Owner.ExpectedRoutingOwnerFencingToken;
        internal string CreateRecoveryId() => Owner.CreateRecoveryId();
        internal DateTime UtcNow() => Prepare.UtcNow();
    }

    /// <summary>Frozen bootstrap evidence. It carries no database mutation authority.</summary>
    internal sealed class ZoneLifecycleRecoveryBootstrapOffer
    {
        private readonly ZoneLifecycleAuthorityCheckpointProof _checkpoint;
        private readonly ZoneOutboxLeaseProof _lease;

        internal ZoneLifecycleRecoveryBootstrapOffer(ZoneLifecycleFullC2 originalC2, string recoveryId,
            ZoneLifecycleAuthorityCheckpointProof checkpoint, ZoneOutboxLeaseProof lease,
            string expectedGatewayInstanceId, long expectedRoutingOwnerFencingToken)
        {
            OriginalC2 = originalC2?.Copy() ?? throw new ArgumentNullException(nameof(originalC2));
            RecoveryId = ZoneLifecycleAuthorityValue.Guid(recoveryId, nameof(recoveryId));
            _checkpoint = checkpoint?.Copy() ?? throw new ArgumentNullException(nameof(checkpoint));
            if (lease == null || lease.Mode != ZoneOutboxOwnershipMode.Recovery || lease.FencingToken <= 0 ||
                !Same(lease.Identity, OriginalC2.PlacementIdentity()) || string.IsNullOrWhiteSpace(lease.HolderId) ||
                string.IsNullOrWhiteSpace(lease.RequestId) || lease.ExpiresUtc.Kind != DateTimeKind.Utc)
                throw new ArgumentException("Exact Recovery lease proof is required.", nameof(lease));
            _lease = new ZoneOutboxLeaseProof(lease.Identity, lease.Mode, lease.FencingToken,
                lease.HolderId, lease.RequestId, lease.ExpiresUtc);
            ExpectedGatewayInstanceId = ZoneLifecycleRecoveryOwnerValue.GatewayInstanceId(
                expectedGatewayInstanceId, nameof(expectedGatewayInstanceId));
            if (expectedRoutingOwnerFencingToken <= 0) throw new ArgumentOutOfRangeException(nameof(expectedRoutingOwnerFencingToken));
            ExpectedRoutingOwnerFencingToken = expectedRoutingOwnerFencingToken;
        }

        internal ZoneLifecycleFullC2 OriginalC2 { get; }
        internal string RecoveryId { get; }
        internal string ExpectedGatewayInstanceId { get; }
        internal long ExpectedRoutingOwnerFencingToken { get; }
        internal string OriginalAuthorityKey => ZoneLifecycleRecoveryOriginalAuthorityKey.Compute(OriginalC2);
        internal string OriginalAuthoritySha256 => ZoneLifecycleRecoveryOriginalAuthorityKey.ComputeSha256(OriginalC2);
        internal ZoneLifecycleAuthorityCheckpointProof Checkpoint => _checkpoint.Copy();
        internal ZoneOutboxLeaseProof RecoveryLease => new ZoneOutboxLeaseProof(_lease.Identity, _lease.Mode,
            _lease.FencingToken, _lease.HolderId, _lease.RequestId, _lease.ExpiresUtc);

        private static bool Same(ZoneOutboxIdentity lease, ZoneLifecyclePlacementIdentity expected) =>
            lease != null && expected != null && lease.ZoneId == expected.ZoneId &&
            lease.RuntimeGeneration == expected.ZoneGeneration && lease.UserId == expected.UserId &&
            lease.SessionEpoch == expected.SessionEpoch && lease.PlacementId == expected.PlacementId;
    }

    internal enum ZoneLifecycleRecoveryProofRefreshState
    {
        Prepared,
        ClaimPending,
        Claimed,
        CheckpointPending,
    }

    /// <summary>
    /// Opaque placement-local authority to refresh only the exact retained Recovery lease proof.
    /// It carries no authority to mutate the lifecycle sidecar or repeat a completed database effect.
    /// </summary>
    internal sealed class ZoneLifecycleRecoveryProofRefreshCapability
    {
        private readonly ZoneLifecycleAuthorityCheckpointProof _checkpoint;
        private readonly ZoneOutboxLeaseProof _lease;
        private readonly ZoneLifecycleOutboxSnapshot _outbox;

        internal ZoneLifecycleRecoveryProofRefreshCapability(ZoneLifecycleAuthorityHandle owner,
            ZoneLifecycleRecoveryProofRefreshState state, string bootstrapAttemptId, long proofRevision,
            long ownerBindingRevision, ZoneLifecycleAuthorityCheckpointProof checkpoint,
            ZoneOutboxLeaseProof lease, ZoneLifecycleOutboxSnapshot outbox,
            ZoneLifecycleRecoveryClaimAcknowledgement claim,
            ZoneLifecycleRecoveryRegistrationEcho acceptedRegistration)
        {
            Owner = owner ?? throw new ArgumentNullException(nameof(owner));
            if (!Enum.IsDefined(typeof(ZoneLifecycleRecoveryProofRefreshState), state) || proofRevision <= 0 ||
                ownerBindingRevision < 0 || checkpoint == null || lease == null || outbox == null)
                throw new ArgumentException("Recovery proof refresh evidence is incomplete.");
            State = state;
            BootstrapAttemptId = ZoneLifecycleAuthorityValue.Guid(bootstrapAttemptId, nameof(bootstrapAttemptId));
            ProofRevision = proofRevision;
            OwnerBindingRevision = ownerBindingRevision;
            _checkpoint = checkpoint.Copy();
            _lease = new ZoneOutboxLeaseProof(lease.Identity, lease.Mode, lease.FencingToken,
                lease.HolderId, lease.RequestId, lease.ExpiresUtc);
            _outbox = outbox.Copy();
            Claim = claim;
            AcceptedRegistration = acceptedRegistration;
        }

        internal ZoneLifecycleAuthorityHandle Owner { get; }
        internal ZoneLifecycleRecoveryProofRefreshState State { get; }
        internal string BootstrapAttemptId { get; }
        internal long ProofRevision { get; }
        internal long OwnerBindingRevision { get; }
        internal ZoneLifecycleRecoveryClaimAcknowledgement Claim { get; }
        internal ZoneLifecycleRecoveryRegistrationEcho AcceptedRegistration { get; }
        internal string PlacementId => _lease.Identity.PlacementId;
        internal ZoneLifecycleAuthorityCheckpointProof Checkpoint => _checkpoint.Copy();
        internal ZoneOutboxLeaseProof RecoveryLease => new ZoneOutboxLeaseProof(_lease.Identity, _lease.Mode,
            _lease.FencingToken, _lease.HolderId, _lease.RequestId, _lease.ExpiresUtc);
        internal ZoneLifecycleOutboxSnapshot Outbox => _outbox.Copy();
    }

    /// <summary>
    /// Exact claim returned by Progress after its database transaction commits. P5 must construct it
    /// only from its opaque verified-response boundary; the P1 runtime never derives owner authority
    /// from this DTO and compares it with the owner frozen in the bootstrap request.
    /// </summary>
    internal sealed class ZoneLifecycleRecoveryClaimAcknowledgement
    {
        internal ZoneLifecycleRecoveryClaimAcknowledgement(string userId, string recoveryId,
            string originalAuthorityKey, string originalAuthoritySha256, string gatewayInstanceId,
            long routingOwnerFencingToken, long recoveryEpoch, long claimVersion,
            long sidecarGeneration, string sidecarSha256, string mainPhase, string permitPhase,
            string recoveryRole, string operationIntent, string recoveryAction, string correlationId,
            string authority)
        {
            UserId = ZoneLifecycleAuthorityValue.Text(userId, nameof(userId));
            RecoveryId = ZoneLifecycleAuthorityValue.Guid(recoveryId, nameof(recoveryId));
            if (string.IsNullOrWhiteSpace(originalAuthorityKey) || originalAuthorityKey.Length != 95 ||
                !originalAuthorityKey.StartsWith(ZoneLifecycleRecoveryOriginalAuthorityKey.Prefix, StringComparison.Ordinal))
                throw new ArgumentException("Canonical original authority key required.", nameof(originalAuthorityKey));
            OriginalAuthorityKey = originalAuthorityKey;
            OriginalAuthoritySha256 = ZoneLifecycleAuthorityValue.Hash(originalAuthoritySha256, false, nameof(originalAuthoritySha256));
            GatewayInstanceId = ZoneLifecycleRecoveryOwnerValue.GatewayInstanceId(
                gatewayInstanceId, nameof(gatewayInstanceId));
            if (routingOwnerFencingToken <= 0 || recoveryEpoch <= 0 || claimVersion <= 0 || sidecarGeneration <= 0)
                throw new ArgumentOutOfRangeException();
            RoutingOwnerFencingToken = routingOwnerFencingToken; RecoveryEpoch = recoveryEpoch;
            ClaimVersion = claimVersion; SidecarGeneration = sidecarGeneration;
            SidecarSha256 = ZoneLifecycleAuthorityValue.Hash(sidecarSha256, false, nameof(sidecarSha256));
            if (string.IsNullOrWhiteSpace(mainPhase) || string.IsNullOrWhiteSpace(permitPhase) ||
                string.IsNullOrWhiteSpace(recoveryRole) || string.IsNullOrWhiteSpace(operationIntent) ||
                string.IsNullOrWhiteSpace(recoveryAction) || !IsCanonicalAuthority(authority))
                throw new ArgumentException("Claim state or authority is incomplete.");
            MainPhase = mainPhase; PermitPhase = permitPhase; RecoveryRole = recoveryRole;
            OperationIntent = operationIntent; RecoveryAction = recoveryAction;
            CorrelationId = correlationId == null ? throw new ArgumentNullException(nameof(correlationId)) :
                correlationId.Length == 0 ? string.Empty : ZoneLifecycleAuthorityValue.Guid(correlationId, nameof(correlationId));
            Authority = authority;
        }

        internal string UserId { get; } internal string RecoveryId { get; }
        internal string OriginalAuthorityKey { get; } internal string OriginalAuthoritySha256 { get; }
        internal string GatewayInstanceId { get; } internal long RoutingOwnerFencingToken { get; }
        internal long RecoveryEpoch { get; } internal long ClaimVersion { get; }
        internal long SidecarGeneration { get; } internal string SidecarSha256 { get; }
        internal string MainPhase { get; } internal string PermitPhase { get; } internal string RecoveryRole { get; }
        internal string OperationIntent { get; } internal string RecoveryAction { get; } internal string CorrelationId { get; }
        internal string Authority { get; }

        internal bool EqualsExact(ZoneLifecycleRecoveryClaimAcknowledgement other) => other != null &&
            UserId == other.UserId && RecoveryId == other.RecoveryId && OriginalAuthorityKey == other.OriginalAuthorityKey &&
            OriginalAuthoritySha256 == other.OriginalAuthoritySha256 && GatewayInstanceId == other.GatewayInstanceId &&
            RoutingOwnerFencingToken == other.RoutingOwnerFencingToken && RecoveryEpoch == other.RecoveryEpoch &&
            ClaimVersion == other.ClaimVersion && SidecarGeneration == other.SidecarGeneration &&
            SidecarSha256 == other.SidecarSha256 && MainPhase == other.MainPhase && PermitPhase == other.PermitPhase &&
            RecoveryRole == other.RecoveryRole && OperationIntent == other.OperationIntent &&
            RecoveryAction == other.RecoveryAction && CorrelationId == other.CorrelationId && Authority == other.Authority;

        private static bool IsCanonicalAuthority(string value)
        {
            if (value == null || value.Length != 43) return false;
            foreach (char c in value)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                    return false;
            return true;
        }
    }

    /// <summary>
    /// Placement-local issuer for a Host-authenticated registration. Capabilities are sealed references;
    /// replacing or revoking the current registration invalidates every queued operation that captured it.
    /// </summary>
    internal sealed class ZoneLifecycleRecoveryRegistrationIssuer
    {
        private readonly object _gate = new object();
        private readonly object _owner;
        private long _revision;
        private Capability _current;
        private ZoneLifecycleRecoveryRegistrationEcho _boundEcho;

        internal ZoneLifecycleRecoveryRegistrationIssuer(object owner)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        }

        internal sealed class Capability
        {
            internal Capability(ZoneLifecycleRecoveryRegistrationIssuer issuer, object owner, long issuerRevision)
            {
                Issuer = issuer; Owner = owner; IssuerRevision = issuerRevision;
            }

            internal ZoneLifecycleRecoveryRegistrationIssuer Issuer { get; }
            internal object Owner { get; }
            internal long IssuerRevision { get; }
        }

        /// <summary>Called only after the Host accepts the current authenticated registration.</summary>
        internal Capability Replace()
        {
            lock (_gate)
            {
                if (_revision == long.MaxValue) throw new InvalidOperationException("Recovery registration revision is exhausted.");
                _current = new Capability(this, _owner, ++_revision);
                _boundEcho = null;
                return _current;
            }
        }

        internal bool Revoke(Capability capability)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_current, capability)) return false;
                _current = null;
                _boundEcho = null;
                if (_revision != long.MaxValue) _revision++;
                return true;
            }
        }

        internal bool IsCurrent(Capability capability)
        {
            lock (_gate) return IsCurrentLocked(capability);
        }

        internal bool IsCurrentBound(Capability capability, ZoneLifecycleRecoveryRegistrationEcho echo)
        {
            lock (_gate) return IsCurrentLocked(capability) && _boundEcho != null && _boundEcho.EqualsExact(echo);
        }

        /// <summary>
        /// The first verified successful result binds the database registration tuple to the current peer
        /// capability. The runtime mutation executes under the same issuer lock, so revoke/replace cannot race it.
        /// </summary>
        internal bool TryBindAndApply(Capability capability, ZoneLifecycleRecoveryRegistrationEcho result,
            Func<bool> apply)
        {
            if (result == null || apply == null) return false;
            lock (_gate)
            {
                if (!IsCurrentLocked(capability) || _boundEcho != null && !_boundEcho.EqualsExact(result)) return false;
                if (!apply()) return false;
                if (_boundEcho == null) _boundEcho = result;
                return true;
            }
        }

        private bool IsCurrentLocked(Capability capability) => capability != null &&
            ReferenceEquals(capability.Issuer, this) && ReferenceEquals(capability.Owner, _owner) &&
            ReferenceEquals(_current, capability) && capability.IssuerRevision == _revision;
    }

    /// <summary>
    /// Frozen, placement-owned request evidence before the concrete wire packet has been hashed.
    /// A draft is not sendable and cannot be used by any ACK transition.
    /// </summary>
    internal sealed class ZoneLifecycleRecoveryRequestDraft
    {
        private readonly ZoneLifecycleAuthorityCheckpointProof _checkpoint;
        private readonly ZoneOutboxLeaseProof _lease;
        private readonly ZoneLifecycleOutboxSnapshot _outbox;

        internal ZoneLifecycleRecoveryRequestDraft(ZoneLifecycleAuthorityHandle owner,
            ZoneLifecycleRecoveryRequestKind kind, string bootstrapAttemptId, long proofRevision,
            long ownerBindingRevision,
            ZoneLifecycleRecoveryRegistrationEcho previousRegistration,
            ZoneLifecycleRecoveryRegistrationIssuer.Capability requestCapability,
            ZoneLifecycleAuthorityCheckpointProof checkpoint, ZoneOutboxLeaseProof lease,
            ZoneLifecycleOutboxSnapshot outbox, ZoneLifecycleRecoveryClaimAcknowledgement previousClaim)
        {
            Owner = owner ?? throw new ArgumentNullException(nameof(owner));
            bool bootstrap = kind == ZoneLifecycleRecoveryRequestKind.BootstrapHello;
            if (!Enum.IsDefined(typeof(ZoneLifecycleRecoveryRequestKind), kind) || proofRevision <= 0 ||
                (bootstrap ? ownerBindingRevision != 0 || previousRegistration != null || requestCapability != null :
                    ownerBindingRevision <= 0 || previousRegistration == null || requestCapability == null) ||
                checkpoint == null || lease == null || outbox == null)
                throw new ArgumentException("Recovery request evidence is incomplete.");
            Kind = kind;
            BootstrapAttemptId = ZoneLifecycleAuthorityValue.Guid(bootstrapAttemptId, nameof(bootstrapAttemptId));
            ProofRevision = proofRevision;
            OwnerBindingRevision = ownerBindingRevision;
            PreviousRegistration = previousRegistration;
            RequestCapability = requestCapability;
            RequestCapabilityRevision = requestCapability?.IssuerRevision ?? 0;
            _checkpoint = checkpoint.Copy();
            _lease = new ZoneOutboxLeaseProof(lease.Identity, lease.Mode, lease.FencingToken,
                lease.HolderId, lease.RequestId, lease.ExpiresUtc);
            _outbox = outbox.Copy();
            PreviousClaim = previousClaim;
        }

        internal ZoneLifecycleAuthorityHandle Owner { get; }
        internal ZoneLifecycleRecoveryRequestKind Kind { get; }
        internal string BootstrapAttemptId { get; }
        internal long ProofRevision { get; }
        internal long OwnerBindingRevision { get; }
        internal ZoneLifecycleRecoveryRegistrationEcho PreviousRegistration { get; }
        internal ZoneLifecycleRecoveryRegistrationIssuer.Capability RequestCapability { get; }
        internal long RequestCapabilityRevision { get; }
        internal ZoneLifecycleRecoveryClaimAcknowledgement PreviousClaim { get; }
        internal ZoneLifecycleAuthorityCheckpointProof Checkpoint => _checkpoint.Copy();
        internal ZoneOutboxLeaseProof RecoveryLease => new ZoneOutboxLeaseProof(_lease.Identity, _lease.Mode,
            _lease.FencingToken, _lease.HolderId, _lease.RequestId, _lease.ExpiresUtc);
        internal ZoneLifecycleOutboxSnapshot Outbox => _outbox.Copy();

        internal bool EqualsExact(ZoneLifecycleRecoveryRequestDraft other) => other != null &&
            ReferenceEquals(Owner, other.Owner) && Kind == other.Kind && BootstrapAttemptId == other.BootstrapAttemptId &&
            ProofRevision == other.ProofRevision && OwnerBindingRevision == other.OwnerBindingRevision &&
            (PreviousRegistration == null ? other.PreviousRegistration == null : PreviousRegistration.EqualsExact(other.PreviousRegistration)) &&
            ReferenceEquals(RequestCapability, other.RequestCapability) && RequestCapabilityRevision == other.RequestCapabilityRevision &&
            (PreviousClaim == null ? other.PreviousClaim == null : PreviousClaim.EqualsExact(other.PreviousClaim)) &&
            SameCheckpoint(_checkpoint, other._checkpoint) && SameLease(_lease, other._lease) &&
            SameOutbox(_outbox, other._outbox);

        private static bool SameCheckpoint(ZoneLifecycleAuthorityCheckpointProof a, ZoneLifecycleAuthorityCheckpointProof b) =>
            a.CurrentGeneration == b.CurrentGeneration && a.CurrentSha256 == b.CurrentSha256 &&
            ZoneLifecycleAuthorityValue.BytesEqual(a.CurrentBytes, b.CurrentBytes) && a.HasPrevious == b.HasPrevious &&
            (!a.HasPrevious || a.PreviousGeneration == b.PreviousGeneration && a.PreviousSha256 == b.PreviousSha256 &&
             ZoneLifecycleAuthorityValue.BytesEqual(a.PreviousBytes, b.PreviousBytes));
        private static bool SameLease(ZoneOutboxLeaseProof a, ZoneOutboxLeaseProof b) => a.Mode == b.Mode &&
            a.FencingToken == b.FencingToken && a.HolderId == b.HolderId && a.RequestId == b.RequestId &&
            a.ExpiresUtc == b.ExpiresUtc && SameIdentity(a.Identity, b.Identity);
        private static bool SameOutbox(ZoneLifecycleOutboxSnapshot a, ZoneLifecycleOutboxSnapshot b) =>
            a.Identity.Equals(b.Identity) && a.SealState == b.SealState &&
            a.LastIssuedSequence == b.LastIssuedSequence &&
            a.LastAcknowledgedSequence == b.LastAcknowledgedSequence && a.FinalSequence == b.FinalSequence;
        private static bool SameIdentity(ZoneOutboxIdentity a, ZoneOutboxIdentity b) => a != null && b != null &&
            a.ZoneId == b.ZoneId && a.RuntimeGeneration == b.RuntimeGeneration && a.UserId == b.UserId &&
            a.SessionEpoch == b.SessionEpoch && a.PlacementId == b.PlacementId;
    }

    /// <summary>
    /// A draft bound once to the digest of its concrete A request packet. Only this type is accepted
    /// by owner-binding and claim/checkpoint ACK transitions.
    /// </summary>
    internal sealed class ZoneLifecycleRecoveryRequestSnapshot
    {
        internal ZoneLifecycleRecoveryRequestSnapshot(ZoneLifecycleRecoveryRequestDraft draft,
            string requestSha256)
        {
            Draft = draft ?? throw new ArgumentNullException(nameof(draft));
            RequestSha256 = ZoneLifecycleAuthorityValue.Hash(requestSha256, false, nameof(requestSha256));
        }

        internal ZoneLifecycleRecoveryRequestDraft Draft { get; }
        internal ZoneLifecycleAuthorityHandle Owner => Draft.Owner;
        internal ZoneLifecycleRecoveryRequestKind Kind => Draft.Kind;
        internal string BootstrapAttemptId => Draft.BootstrapAttemptId;
        internal long ProofRevision => Draft.ProofRevision;
        internal long OwnerBindingRevision => Draft.OwnerBindingRevision;
        internal string RequestSha256 { get; }
        internal ZoneLifecycleRecoveryRegistrationEcho PreviousRegistration => Draft.PreviousRegistration;
        internal ZoneLifecycleRecoveryRegistrationIssuer.Capability RequestCapability => Draft.RequestCapability;
        internal long RequestCapabilityRevision => Draft.RequestCapabilityRevision;
        internal ZoneLifecycleRecoveryClaimAcknowledgement PreviousClaim => Draft.PreviousClaim;
        internal ZoneLifecycleAuthorityCheckpointProof Checkpoint => Draft.Checkpoint;
        internal ZoneOutboxLeaseProof RecoveryLease => Draft.RecoveryLease;
        internal ZoneLifecycleOutboxSnapshot Outbox => Draft.Outbox;

        internal bool EqualsExact(ZoneLifecycleRecoveryRequestSnapshot other) => other != null &&
            Draft.EqualsExact(other.Draft) && RequestSha256 == other.RequestSha256;
    }

    internal sealed class ZoneLifecycleRecoveryInitialOwnerBinding
    {
        internal ZoneLifecycleRecoveryInitialOwnerBinding(ZoneLifecycleRecoveryRequestSnapshot bootstrapHello,
            ZoneLifecycleRecoveryBootstrapOwnerBinding owner,
            ZoneLifecycleRecoveryRegistrationIssuer.Capability acceptedRegistration,
            ZoneLifecycleRecoveryRegistrationEcho resultRegistration,
            long ownerBindingRevision)
        {
            if (bootstrapHello == null || bootstrapHello.Kind != ZoneLifecycleRecoveryRequestKind.BootstrapHello ||
                owner == null || acceptedRegistration == null || resultRegistration == null || ownerBindingRevision != 1 ||
                owner.ExpectedGatewayInstanceId != resultRegistration.GatewayInstanceId ||
                owner.ExpectedRoutingOwnerFencingToken != resultRegistration.RoutingOwnerFencingToken)
                throw new ArgumentException("Initial recovery owner binding is incomplete.");
            BootstrapHello = bootstrapHello; Owner = owner; AcceptedRegistration = acceptedRegistration;
            ResultRegistration = resultRegistration; OwnerBindingRevision = ownerBindingRevision;
        }

        internal ZoneLifecycleRecoveryRequestSnapshot BootstrapHello { get; }
        internal ZoneLifecycleRecoveryBootstrapOwnerBinding Owner { get; }
        internal ZoneLifecycleRecoveryRegistrationIssuer.Capability AcceptedRegistration { get; }
        internal ZoneLifecycleRecoveryRegistrationEcho ResultRegistration { get; }
        internal long OwnerBindingRevision { get; }
    }

    /// <summary>Typed ACK already shape-checked by the future wire boundary; the runtime still verifies every echo.</summary>
    internal sealed class ZoneLifecycleRecoveryVerifiedClaimAck
    {
        internal ZoneLifecycleRecoveryVerifiedClaimAck(ZoneLifecycleRecoveryClaimAckKind kind,
            ZoneLifecycleRecoveryRequestSnapshot request,
            ZoneLifecycleRecoveryRegistrationIssuer.Capability currentRegistration,
            ZoneLifecycleRecoveryRegistrationEcho resultRegistration,
            long ownerBindingRevision, long previousRecoveryEpoch, long previousClaimVersion,
            long previousSidecarGeneration, string previousSidecarSha256,
            ZoneLifecycleRecoveryClaimAcknowledgement claim)
        {
            if (!Enum.IsDefined(typeof(ZoneLifecycleRecoveryClaimAckKind), kind) || request == null ||
                currentRegistration == null || resultRegistration == null || ownerBindingRevision <= 0 ||
                kind != ZoneLifecycleRecoveryClaimAckKind.PreClaimRebind && claim == null)
                throw new ArgumentException("Typed recovery acknowledgement is incomplete.");
            Kind = kind; Request = request; CurrentRegistration = currentRegistration;
            ResultRegistration = resultRegistration;
            OwnerBindingRevision = ownerBindingRevision;
            PreviousRecoveryEpoch = previousRecoveryEpoch;
            PreviousClaimVersion = previousClaimVersion;
            PreviousSidecarGeneration = previousSidecarGeneration;
            PreviousSidecarSha256 = previousSidecarGeneration == 0 && string.IsNullOrEmpty(previousSidecarSha256) ?
                string.Empty : ZoneLifecycleAuthorityValue.Hash(previousSidecarSha256, false, nameof(previousSidecarSha256));
            Claim = claim;
        }

        internal ZoneLifecycleRecoveryClaimAckKind Kind { get; }
        internal ZoneLifecycleRecoveryRequestSnapshot Request { get; }
        internal ZoneLifecycleRecoveryRegistrationIssuer.Capability CurrentRegistration { get; }
        internal ZoneLifecycleRecoveryRegistrationEcho ResultRegistration { get; }
        internal long OwnerBindingRevision { get; }
        internal long PreviousRecoveryEpoch { get; }
        internal long PreviousClaimVersion { get; }
        internal long PreviousSidecarGeneration { get; }
        internal string PreviousSidecarSha256 { get; }
        internal ZoneLifecycleRecoveryClaimAcknowledgement Claim { get; }

        internal bool EqualsExact(ZoneLifecycleRecoveryVerifiedClaimAck other) => other != null && Kind == other.Kind &&
            Request.EqualsExact(other.Request) && ReferenceEquals(CurrentRegistration, other.CurrentRegistration) &&
            ResultRegistration.EqualsExact(other.ResultRegistration) &&
            OwnerBindingRevision == other.OwnerBindingRevision && PreviousRecoveryEpoch == other.PreviousRecoveryEpoch &&
            PreviousClaimVersion == other.PreviousClaimVersion && PreviousSidecarGeneration == other.PreviousSidecarGeneration &&
            PreviousSidecarSha256 == other.PreviousSidecarSha256 &&
            (Claim == null ? other.Claim == null : Claim.EqualsExact(other.Claim));
    }

    internal sealed class ZoneLifecycleAuthorityOpenException : InvalidOperationException
    {
        internal ZoneLifecycleAuthorityOpenException(ZoneLifecycleAuthorityLoad result, string message) : base(message) { Result = result; }
        internal ZoneLifecycleAuthorityLoad Result { get; }
    }

    /// <summary>
    /// Placement-scoped runtime ownership of an open authority sidecar. The outbox owns the common
    /// lease until the source-retirement handoff explicitly transfers both resources.
    /// </summary>
    internal sealed class ZoneLifecycleAuthorityHandle
    {
        internal static readonly TimeSpan RecoveryBootstrapMinimumLeaseRemaining = TimeSpan.FromSeconds(11);
        private readonly object _gate = new object();
        private readonly ZoneLifecycleAuthoritySidecar _sidecar;
        private readonly IZoneOutboxOwnershipLease _lease;
        private readonly ZoneLifecycleOutboxLeaseAdapter _leaseAdapter;
        private readonly bool _recovery;
        private readonly Func<DateTime> _utcNow;
        private bool _checkpointPending, _claimPending, _bootstrapPrepared, _bootstrapEnterAttempted,
            _bootstrapTerminal, _closed, _transferred;
        private ZoneLifecycleRecoveryBootstrapOffer _bootstrapOffer;
        private ZoneLifecycleRecoveryClaimAcknowledgement _claim;
        private ZoneLifecycleRecoveryBootstrapPrepareRequest _bootstrapPrepare;
        private ZoneLifecycleAuthorityCheckpointProof _preparedCheckpoint;
        private ZoneOutboxLeaseProof _preparedLease;
        private ZoneLifecycleOutboxSnapshot _preparedOutbox;
        private readonly ZoneLifecycleRecoveryRegistrationIssuer _registrationIssuer;
        private string _bootstrapAttemptId;
        private long _proofRevision, _ownerBindingRevision;
        private ZoneLifecycleRecoveryRegistrationIssuer.Capability _acceptedRegistrationCapability;
        private ZoneLifecycleRecoveryRegistrationEcho _acceptedRegistration;
        private ZoneLifecycleRecoveryRequestDraft _lastAcceptedRequestDraft;
        private ZoneLifecycleRecoveryRequestSnapshot _lastAcceptedRequest;
        private ZoneLifecycleRecoveryVerifiedClaimAck _lastAcceptedAcknowledgement;
        private ZoneLifecycleRecoveryProofRefreshCapability _proofRefreshCapability;

        private ZoneLifecycleAuthorityHandle(ZoneLifecycleAuthoritySidecar sidecar, IZoneOutboxOwnershipLease lease,
            bool recovery, bool checkpointPending, Func<DateTime> utcNow = null)
        {
            _sidecar = sidecar ?? throw new ArgumentNullException(nameof(sidecar));
            _lease = lease ?? throw new ArgumentNullException(nameof(lease));
            _leaseAdapter = new ZoneLifecycleOutboxLeaseAdapter(lease);
            _recovery = recovery; _checkpointPending = checkpointPending; _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _registrationIssuer = new ZoneLifecycleRecoveryRegistrationIssuer(this);
        }

        internal static ZoneLifecycleAuthorityHandle CreateAuthorized(ZoneLifecycleAuthorizedOpenRequest request,
            IZoneOutboxOwnershipLease lease, IZoneLifecycleAuthorityWriteFaultInjector faults = null)
        {
            if (request == null || lease == null) throw new ArgumentNullException(request == null ? nameof(request) : nameof(lease));
            var adapter = new ZoneLifecycleOutboxLeaseAdapter(lease);
            if (adapter.Mode != ZoneLifecycleLeaseMode.Active || !adapter.Identity.Equals(request.OriginalC2.PlacementIdentity()))
                throw new InvalidOperationException("Authorized lifecycle creation requires the exact active placement lease.");
            var sidecar = new ZoneLifecycleAuthoritySidecar(request.AuthorityRoot, adapter.Identity,
                request.MaximumAuthorities, request.AuthorityDiskBudgetBytes, faults);
            try
            {
                ZoneLifecycleSignedHandoff handoff = request.Handoff;
                ZoneLifecycleCorrelations correlations = handoff == null ? new ZoneLifecycleCorrelations() :
                    new ZoneLifecycleCorrelations(transferId: handoff.TransferId, handoffId: handoff.HandoffId,
                        handoffPayloadHash: handoff.PayloadHash);
                var initial = new ZoneLifecycleAuthorityRecord(1, request.Role, ZoneLifecycleAuthorityPhase.ReadyAuthorized,
                    ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.None, ZoneLifecycleRecoveryAction.None,
                    request.OriginalC2, new ZoneLifecycleOriginalLease(adapter.Identity, adapter.Mode, adapter.FencingToken),
                    new ZoneLifecycleOutboxSnapshot(adapter.Identity, ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1),
                    correlations, handoff: handoff);
                sidecar.CreateAuthorized(initial, adapter);
                return new ZoneLifecycleAuthorityHandle(sidecar, lease, false, false);
            }
            catch { sidecar.Dispose(); throw; }
        }

        internal static ZoneLifecycleAuthorityHandle OpenRecovery(ZoneLifecycleRecoveryOpenRequest request,
            IZoneOutboxOwnershipLease lease, IZoneLifecycleAuthorityWriteFaultInjector faults = null)
        {
            if (request == null || lease == null) throw new ArgumentNullException(request == null ? nameof(request) : nameof(lease));
            var adapter = new ZoneLifecycleOutboxLeaseAdapter(lease);
            if (adapter.Mode != ZoneLifecycleLeaseMode.Recovery || !adapter.Identity.Equals(request.ExpectedOriginalC2.PlacementIdentity()))
                throw new InvalidOperationException("Lifecycle recovery requires the exact recovery placement lease.");
            var sidecar = new ZoneLifecycleAuthoritySidecar(request.AuthorityRoot, adapter.Identity,
                request.MaximumAuthorities, request.AuthorityDiskBudgetBytes, faults);
            try
            {
                ZoneLifecycleAuthorityLoad load = sidecar.OpenExisting(out ZoneLifecycleAuthorityRecord record);
                if (load != ZoneLifecycleAuthorityLoad.Valid)
                    throw new ZoneLifecycleAuthorityOpenException(load, "Lifecycle authority could not be opened for recovery.");
                if (!record.OriginalC2.Equals(request.ExpectedOriginalC2))
                    throw new ZoneLifecycleAuthorityOpenException(ZoneLifecycleAuthorityLoad.HardCorruption, "Lifecycle authority Original C2 differs.");
                ZoneLifecycleAuthorityCheckpointProof proof = sidecar.CaptureCheckpointProof();
                bool current = proof.CurrentGeneration == request.DatabaseCheckpointGeneration && proof.CurrentSha256 == request.DatabaseCheckpointSha256;
                bool previous = proof.HasPrevious && proof.PreviousGeneration == request.DatabaseCheckpointGeneration && proof.PreviousSha256 == request.DatabaseCheckpointSha256;
                if (!current && !previous)
                    throw new ZoneLifecycleAuthorityOpenException(ZoneLifecycleAuthorityLoad.RecoveryRequired, "Database checkpoint matches neither retained authority slot.");
                return new ZoneLifecycleAuthorityHandle(sidecar, lease, true, previous);
            }
            catch { sidecar.Dispose(); throw; }
        }

        internal static ZoneLifecycleAuthorityHandle OpenRecoveryBootstrap(ZoneLifecycleRecoveryBootstrapPrepareRequest request,
            IZoneOutboxOwnershipLease lease, IZoneLifecycleAuthorityWriteFaultInjector faults = null)
        {
            if (request == null || lease == null) throw new ArgumentNullException(request == null ? nameof(request) : nameof(lease));
            var adapter = new ZoneLifecycleOutboxLeaseAdapter(lease);
            if (adapter.Mode != ZoneLifecycleLeaseMode.Recovery || !adapter.Identity.Equals(request.ExpectedOriginalC2.PlacementIdentity()))
                throw new InvalidOperationException("Lifecycle recovery bootstrap requires the exact Recovery placement lease.");
            var sidecar = new ZoneLifecycleAuthoritySidecar(request.AuthorityRoot, adapter.Identity,
                request.MaximumAuthorities, request.AuthorityDiskBudgetBytes, faults);
            try
            {
                ZoneLifecycleAuthorityLoad load = sidecar.OpenExisting(out ZoneLifecycleAuthorityRecord record);
                if (load != ZoneLifecycleAuthorityLoad.Valid)
                    throw new ZoneLifecycleAuthorityOpenException(load, "Lifecycle authority could not be opened for bootstrap.");
                if (!record.OriginalC2.Equals(request.ExpectedOriginalC2))
                    throw new ZoneLifecycleAuthorityOpenException(ZoneLifecycleAuthorityLoad.HardCorruption, "Lifecycle authority Original C2 differs.");
                return new ZoneLifecycleAuthorityHandle(sidecar, lease, true, false, request.UtcNow);
            }
            catch { sidecar.Dispose(); throw; }
        }

        internal void PrepareRecoveryBootstrap(ZoneLifecycleRecoveryBootstrapPrepareRequest request,
            ZoneLifecycleOutboxSnapshot outbox)
        {
            if (request == null || outbox == null)
                throw new ArgumentNullException(request == null ? nameof(request) : nameof(outbox));
            lock (_gate)
            {
                EnsureOpen();
                if (!_recovery || _claimPending || _bootstrapPrepared || _bootstrapOffer != null || _claim != null ||
                    _bootstrapTerminal || _bootstrapEnterAttempted)
                    throw new InvalidOperationException("Recovery bootstrap state is not clean.");
                ZoneLifecycleFullC2 originalC2 = _sidecar.Current.OriginalC2;
                if (!originalC2.Equals(request.ExpectedOriginalC2) ||
                    !TryCaptureRecoveryLease(RecoveryBootstrapMinimumLeaseRemaining, out ZoneOutboxLeaseProof leaseProof))
                    throw new InvalidOperationException("Current exact Recovery lease proof is required.");
                ZoneLifecycleAuthorityRecord current = _sidecar.Current;
                _bootstrapPrepare = request;
                _preparedCheckpoint = _sidecar.CaptureCheckpointProof();
                _preparedLease = CopyLease(leaseProof);
                _preparedOutbox = outbox.Copy();
                if (_bootstrapAttemptId == null) _bootstrapAttemptId = Guid.NewGuid().ToString("D");
                if (_proofRevision == 0) _proofRevision = 1;
                _bootstrapPrepared = true;
                _bootstrapTerminal = current.Phase == ZoneLifecycleAuthorityPhase.Confirmed &&
                    current.Correlations.RecoveryId.Length == 0;
            }
        }

        internal bool CanEnterRecoveryClaimPending(ZoneLifecycleRecoveryBootstrapOwnerBinding owner,
            ZoneLifecycleOutboxSnapshot outbox)
        {
            if (owner == null || outbox == null) return false;
            lock (_gate)
            {
                EnsureOpen();
                return !_bootstrapEnterAttempted && PreparedStateMatches(owner, outbox, false, out _);
            }
        }

        internal bool CanEnterRecoveryClaimPending(ZoneLifecycleRecoveryInitialOwnerBinding binding,
            ZoneLifecycleOutboxSnapshot outbox)
        {
            if (binding == null || outbox == null) return false;
            lock (_gate)
            {
                EnsureOpen();
                return !_bootstrapEnterAttempted && CurrentBootstrapHello(binding.BootstrapHello) &&
                    ReferenceEquals(binding.AcceptedRegistration.Issuer, _registrationIssuer) &&
                    binding.AcceptedRegistration.Issuer.IsCurrent(binding.AcceptedRegistration) &&
                    PreparedStateMatches(binding.Owner, outbox, false, out _);
            }
        }

        internal void EnterRecoveryClaimPending(ZoneLifecycleRecoveryBootstrapOwnerBinding owner,
            ZoneLifecycleOutboxSnapshot outbox)
            => EnterRecoveryClaimPendingCore(owner, outbox, null, null, null, 1);

        internal void EnterRecoveryClaimPending(ZoneLifecycleRecoveryInitialOwnerBinding binding,
            ZoneLifecycleOutboxSnapshot outbox)
        {
            if (binding == null) throw new ArgumentNullException(nameof(binding));
            EnterRecoveryClaimPendingCore(binding.Owner, outbox, binding.BootstrapHello,
                binding.AcceptedRegistration, binding.ResultRegistration, binding.OwnerBindingRevision);
        }

        private void EnterRecoveryClaimPendingCore(ZoneLifecycleRecoveryBootstrapOwnerBinding owner,
            ZoneLifecycleOutboxSnapshot outbox, ZoneLifecycleRecoveryRequestSnapshot bootstrapHello,
            ZoneLifecycleRecoveryRegistrationIssuer.Capability acceptedRegistration,
            ZoneLifecycleRecoveryRegistrationEcho resultRegistration, long ownerBindingRevision)
        {
            if (owner == null || outbox == null)
                throw new ArgumentNullException(owner == null ? nameof(owner) : nameof(outbox));
            lock (_gate)
            {
                EnsureOpen();
                if (!_bootstrapPrepared || _bootstrapTerminal || _bootstrapEnterAttempted)
                    throw new InvalidOperationException("Recovery bootstrap was not prepared for entry.");
                bool ownerKnownCompatibility = acceptedRegistration == null;
                if (ownerKnownCompatibility) _bootstrapEnterAttempted = true;
                if (bootstrapHello != null && (!CurrentBootstrapHello(bootstrapHello) ||
                    acceptedRegistration == null || !acceptedRegistration.Issuer.IsCurrent(acceptedRegistration) ||
                    !ReferenceEquals(acceptedRegistration.Issuer, _registrationIssuer) ||
                    resultRegistration == null || owner.ExpectedGatewayInstanceId != resultRegistration.GatewayInstanceId ||
                    owner.ExpectedRoutingOwnerFencingToken != resultRegistration.RoutingOwnerFencingToken || ownerBindingRevision != 1))
                    throw new InvalidOperationException("Initial recovery owner binding is no longer current.");
                Func<bool> enter = () =>
                {
                    if (!PreparedStateMatches(owner, outbox, true, out ZoneOutboxLeaseProof leaseProof))
                        return false;
                    // A typed registration that was revoked before this worker reached the issuer lock did
                    // not authorize any durable work. Consume the one-shot attempt only after both the
                    // capability and frozen storage proof are current, immediately before mutation begins.
                    if (!ownerKnownCompatibility) _bootstrapEnterAttempted = true;
                    ZoneLifecycleAuthorityRecord current = _sidecar.Current;
                    if (current.Correlations.RecoveryId.Length == 0)
                    {
                        if (current.Generation == long.MaxValue) throw new InvalidOperationException("Lifecycle generation is exhausted.");
                        string recoveryId = owner.CreateRecoveryId();
                        var correlations = new ZoneLifecycleCorrelations(recoveryId, current.Correlations.RetirementId,
                            current.Correlations.TransferId, current.Correlations.HandoffId, current.Correlations.HandoffPayloadHash);
                        var next = new ZoneLifecycleAuthorityRecord(current.Generation + 1, current.Role, current.Phase,
                            current.PermitPhase, current.OperationIntent, current.RecoveryAction, current.OriginalC2,
                            current.OriginalLease, current.Outbox, correlations, current.Receipt, current.LatestPermit, current.Handoff);
                        _sidecar.Persist(next, _leaseAdapter);
                        current = next;
                    }
                    ZoneLifecycleAuthorityCheckpointProof checkpoint = _sidecar.CaptureCheckpointProof();
                    _bootstrapOffer = new ZoneLifecycleRecoveryBootstrapOffer(current.OriginalC2,
                        current.Correlations.RecoveryId, checkpoint, leaseProof,
                        owner.ExpectedGatewayInstanceId, owner.ExpectedRoutingOwnerFencingToken);
                    _bootstrapPrepared = false;
                    _ownerBindingRevision = ownerBindingRevision;
                    _acceptedRegistrationCapability = acceptedRegistration;
                    _acceptedRegistration = resultRegistration;
                    _lastAcceptedRequest = bootstrapHello;
                    _lastAcceptedAcknowledgement = null;
                    _checkpointPending = true;
                    _claimPending = true;
                    return true;
                };
                bool entered = acceptedRegistration == null ? enter() :
                    acceptedRegistration.Issuer.TryBindAndApply(acceptedRegistration, resultRegistration, enter);
                if (!entered)
                    throw new InvalidOperationException("Prepared recovery bootstrap evidence changed before entry.");
            }
        }

        internal ZoneLifecycleAuthorityRecord Current { get { lock (_gate) { EnsureOpen(); return _sidecar.Current; } } }
        internal bool RecoveryCheckpointPending { get { lock (_gate) { EnsureOpen(); return _checkpointPending; } } }
        internal bool RecoveryClaimPending { get { lock (_gate) { EnsureOpen(); return _claimPending; } } }
        internal bool RecoveryBootstrapPrepared { get { lock (_gate) { EnsureOpen(); return _bootstrapPrepared; } } }
        internal bool RecoveryBootstrapTerminal { get { lock (_gate) { EnsureOpen(); return _bootstrapTerminal; } } }
        internal bool RecoveryBootstrapEnterAttempted { get { lock (_gate) { EnsureOpen(); return _bootstrapEnterAttempted; } } }
        internal ZoneLifecycleRecoveryClaimAcknowledgement RecoveryClaim { get { lock (_gate) { EnsureOpen(); return _claim; } } }
        internal ZoneLifecycleRecoveryRegistrationIssuer RecoveryRegistrationIssuer { get { lock (_gate) { EnsureOpen(); return _registrationIssuer; } } }
        internal bool TryGetRecoveryRegistrationIssuer(out ZoneLifecycleRecoveryRegistrationIssuer issuer)
        {
            lock (_gate)
            {
                issuer = null;
                if (_closed || _bootstrapTerminal) return false;
                issuer = _registrationIssuer;
                return true;
            }
        }

        internal ZoneLifecycleAuthorityCheckpointProof CaptureCheckpointProof() { lock (_gate) { EnsureOpen(); return _sidecar.CaptureCheckpointProof(); } }

        internal bool TryCaptureRecoveryBootstrapHelloDraft(ZoneLifecycleOutboxSnapshot outbox,
            out ZoneLifecycleRecoveryRequestDraft draft)
        {
            draft = null;
            lock (_gate)
            {
                EnsureOpen();
                if (!_bootstrapPrepared || _bootstrapTerminal || _bootstrapAttemptId == null ||
                    _proofRevision <= 0 || !SameOutbox(outbox, _preparedOutbox) ||
                    !SameCheckpoint(_sidecar.CaptureCheckpointProof(), _preparedCheckpoint) ||
                    !RecoveryLeaseMatches(_preparedLease, false)) return false;
                var candidate = new ZoneLifecycleRecoveryRequestDraft(this,
                    ZoneLifecycleRecoveryRequestKind.BootstrapHello, _bootstrapAttemptId, _proofRevision, 0,
                    null, null, _preparedCheckpoint, _preparedLease, _preparedOutbox, null);
                if (_lastAcceptedRequestDraft != null)
                {
                    if (!_lastAcceptedRequestDraft.EqualsExact(candidate)) return false;
                    draft = _lastAcceptedRequestDraft;
                    return true;
                }
                _lastAcceptedRequestDraft = candidate;
                draft = candidate;
                return true;
            }
        }

        internal bool TryBindRecoveryRequest(ZoneLifecycleRecoveryRequestDraft draft, string requestSha256,
            ZoneLifecycleOutboxSnapshot outbox, out ZoneLifecycleRecoveryRequestSnapshot snapshot)
        {
            snapshot = null;
            if (draft == null || outbox == null) return false;
            lock (_gate)
            {
                EnsureOpen();
                if (!ReferenceEquals(_lastAcceptedRequestDraft, draft) ||
                    (draft.Kind == ZoneLifecycleRecoveryRequestKind.BootstrapHello ?
                        !CurrentBootstrapHelloDraft(draft) : !CurrentRequestDraft(draft, outbox, false))) return false;
                var candidate = new ZoneLifecycleRecoveryRequestSnapshot(draft, requestSha256);
                if (_lastAcceptedRequest != null)
                {
                    if (!_lastAcceptedRequest.EqualsExact(candidate)) return false;
                    snapshot = _lastAcceptedRequest;
                    return true;
                }
                _lastAcceptedRequest = candidate;
                _lastAcceptedAcknowledgement = null;
                snapshot = candidate;
                return true;
            }
        }

        internal bool TryCaptureRecoveryBootstrapOffer(out ZoneLifecycleRecoveryBootstrapOffer offer)
        {
            lock (_gate)
            {
                EnsureOpen(); offer = _claimPending && _bootstrapOffer != null &&
                    _bootstrapOffer.RecoveryLease.ExpiresUtc > _utcNow() ? _bootstrapOffer : null;
                return offer != null;
            }
        }

        internal bool TryCaptureRecoveryRequestDraft(ZoneLifecycleRecoveryRequestKind kind,
            ZoneLifecycleRecoveryRegistrationIssuer.Capability registration,
            ZoneLifecycleOutboxSnapshot outbox, out ZoneLifecycleRecoveryRequestDraft draft)
        {
            draft = null;
            if (kind == ZoneLifecycleRecoveryRequestKind.BootstrapHello || registration == null || outbox == null)
                return false;
            lock (_gate)
            {
                EnsureOpen();
                if (_bootstrapAttemptId == null || _proofRevision <= 0 || _ownerBindingRevision <= 0 ||
                    _acceptedRegistration == null ||
                    !ReferenceEquals(registration.Issuer, _registrationIssuer) ||
                    !registration.Issuer.IsCurrent(registration) ||
                    !RecoveryLeaseMatches(_bootstrapOffer?.RecoveryLease, false)) return false;
                ZoneLifecycleAuthorityCheckpointProof checkpoint = _sidecar.CaptureCheckpointProof();
                long ownerRevision = _ownerBindingRevision;
                ZoneLifecycleRecoveryClaimAcknowledgement previous = null;
                switch (kind)
                {
                    case ZoneLifecycleRecoveryRequestKind.RecoveryOffer:
                        if (!_claimPending || _claim != null || _bootstrapOffer == null) return false;
                        break;
                    case ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer:
                        if (_claim == null || _claimPending) return false;
                        previous = _claim;
                        break;
                    case ZoneLifecycleRecoveryRequestKind.CheckpointRequest:
                        if (_claim == null || _claimPending || !_checkpointPending ||
                            !checkpoint.HasPrevious || checkpoint.PreviousGeneration != _claim.SidecarGeneration ||
                            checkpoint.PreviousSha256 != _claim.SidecarSha256) return false;
                        previous = _claim;
                        break;
                    default:
                        return false;
                }
                ZoneOutboxLeaseProof lease = _bootstrapOffer.RecoveryLease;
                var candidate = new ZoneLifecycleRecoveryRequestDraft(this, kind, _bootstrapAttemptId,
                    _proofRevision, ownerRevision, _acceptedRegistration, registration,
                    checkpoint, lease, outbox, previous);
                if (_lastAcceptedRequestDraft != null && _lastAcceptedRequestDraft.EqualsExact(candidate))
                {
                    draft = _lastAcceptedRequestDraft;
                    return true;
                }
                // One placement retains one in-flight typed exchange. A different request cannot replace
                // evidence whose result has not yet been accepted; callers must replay the exact snapshot.
                if (_lastAcceptedRequestDraft != null)
                {
                    bool staleRegistration = _lastAcceptedAcknowledgement == null &&
                        _lastAcceptedRequestDraft.Kind != ZoneLifecycleRecoveryRequestKind.BootstrapHello &&
                        _lastAcceptedRequestDraft.RequestCapability != null &&
                        !_registrationIssuer.IsCurrent(_lastAcceptedRequestDraft.RequestCapability);
                    if (!staleRegistration && (_lastAcceptedRequest == null ||
                        _lastAcceptedAcknowledgement == null &&
                        _lastAcceptedRequest.Kind != ZoneLifecycleRecoveryRequestKind.BootstrapHello))
                        return false;
                }
                _lastAcceptedRequestDraft = candidate;
                _lastAcceptedRequest = null;
                _lastAcceptedAcknowledgement = null;
                draft = candidate;
                return true;
            }
        }

        /// <summary>
        /// Draft of a recovered event offer for a claimed, checkpointed placement. Unlike the typed claim exchange
        /// it occupies nothing: the offer carries the exact current claim over the current record and the
        /// Gateway's acknowledgement changes no claim, so the coordinator validates that reply itself.
        /// </summary>
        internal bool TryCaptureRecoveredEventOfferDraft(ZoneLifecycleRecoveryRegistrationIssuer.Capability registration,
            ZoneLifecycleOutboxSnapshot outbox, out ZoneLifecycleRecoveryRequestDraft draft)
        {
            draft = null;
            if (registration == null || outbox == null) return false;
            lock (_gate)
            {
                EnsureOpen();
                if (_bootstrapAttemptId == null || _proofRevision <= 0 || _ownerBindingRevision <= 0 ||
                    _acceptedRegistration == null || _claim == null || _claimPending || _checkpointPending ||
                    _bootstrapPrepared || _bootstrapTerminal || _transferred ||
                    !ReferenceEquals(registration.Issuer, _registrationIssuer) ||
                    !registration.Issuer.IsCurrent(registration) ||
                    !RecoveryLeaseMatches(_bootstrapOffer?.RecoveryLease, false)) return false;
                ZoneLifecycleAuthorityCheckpointProof checkpoint = _sidecar.CaptureCheckpointProof();
                if (checkpoint.CurrentGeneration != _claim.SidecarGeneration || checkpoint.CurrentSha256 != _claim.SidecarSha256) return false;
                draft = new ZoneLifecycleRecoveryRequestDraft(this, ZoneLifecycleRecoveryRequestKind.RecoveredEventOffer,
                    _bootstrapAttemptId, _proofRevision, _ownerBindingRevision, _acceptedRegistration, registration,
                    checkpoint, _bootstrapOffer.RecoveryLease, outbox, _claim);
                return true;
            }
        }

        internal bool TryCaptureRecoveryProofRefresh(ZoneLifecycleOutboxSnapshot outbox,
            out ZoneLifecycleRecoveryProofRefreshCapability capability)
        {
            capability = null;
            if (outbox == null) return false;
            lock (_gate)
            {
                EnsureOpen();
                // Prepared freezes the outbox validated at Prepare. Later phases freeze the live outbox in
                // the capability itself, like request drafts; the sidecar record keeps an older snapshot.
                if (!TryGetRecoveryProofRefreshState(out ZoneLifecycleRecoveryProofRefreshState state,
                    out ZoneOutboxLeaseProof lease) ||
                    state == ZoneLifecycleRecoveryProofRefreshState.Prepared && !SameOutbox(outbox, _preparedOutbox) ||
                    !RecoveryLeaseOwnershipMatches(lease) || _proofRevision == long.MaxValue) return false;
                ZoneLifecycleAuthorityCheckpointProof checkpoint = _sidecar.CaptureCheckpointProof();
                if (_proofRefreshCapability != null)
                {
                    if (CurrentRecoveryProofRefresh(_proofRefreshCapability, outbox))
                    {
                        capability = _proofRefreshCapability;
                        return true;
                    }
                    _proofRefreshCapability = null;
                }
                capability = new ZoneLifecycleRecoveryProofRefreshCapability(this, state,
                    _bootstrapAttemptId, _proofRevision, _ownerBindingRevision, checkpoint, lease, outbox,
                    _claim, _acceptedRegistration);
                _proofRefreshCapability = capability;
                return true;
            }
        }

        internal bool IsCurrentRecoveryProofRefresh(ZoneLifecycleRecoveryProofRefreshCapability capability,
            ZoneLifecycleOutboxSnapshot outbox)
        {
            if (capability == null || outbox == null) return false;
            lock (_gate)
            {
                EnsureOpen();
                return CurrentRecoveryProofRefresh(capability, outbox);
            }
        }

        internal bool TryRefreshRecoveryProof(ZoneLifecycleRecoveryProofRefreshCapability capability,
            TimeSpan minimumRemaining, Func<ZoneLifecycleOutboxSnapshot> captureOutbox)
        {
            if (capability == null || captureOutbox == null ||
                minimumRemaining != RecoveryBootstrapMinimumLeaseRemaining) return false;
            lock (_gate)
            {
                EnsureOpen();
                ZoneLifecycleOutboxSnapshot before = captureOutbox();
                if (!CurrentRecoveryProofRefresh(capability, before) ||
                    !(_lease is IZoneOutboxAuthoritativeLease authoritative)) return false;
                ZoneOutboxLeaseProof expected = capability.RecoveryLease;
                if (!authoritative.TryRefreshAndCapture(minimumRemaining, out ZoneOutboxLeaseProof current) ||
                    current == null || !SameLease(current, expected) ||
                    current.ExpiresUtc.Kind != DateTimeKind.Utc ||
                    current.ExpiresUtc <= expected.ExpiresUtc ||
                    current.ExpiresUtc - _utcNow() < minimumRemaining) return false;
                ZoneLifecycleOutboxSnapshot after = captureOutbox();
                if (!CurrentRecoveryProofRefresh(capability, after) || _proofRevision == long.MaxValue)
                    return false;

                if (capability.State == ZoneLifecycleRecoveryProofRefreshState.Prepared)
                    _preparedLease = CopyLease(current);
                else
                {
                    ZoneLifecycleAuthorityRecord record = _sidecar.Current;
                    if (_bootstrapOffer == null || record.Correlations.RecoveryId != _bootstrapOffer.RecoveryId)
                        return false;
                    _bootstrapOffer = new ZoneLifecycleRecoveryBootstrapOffer(record.OriginalC2,
                        record.Correlations.RecoveryId, _sidecar.CaptureCheckpointProof(), current,
                        _bootstrapOffer.ExpectedGatewayInstanceId,
                        _bootstrapOffer.ExpectedRoutingOwnerFencingToken);
                }
                _proofRevision++;
                _proofRefreshCapability = null;
                _lastAcceptedRequestDraft = null;
                _lastAcceptedRequest = null;
                _lastAcceptedAcknowledgement = null;
                return true;
            }
        }

        private bool CurrentRecoveryProofRefresh(ZoneLifecycleRecoveryProofRefreshCapability capability,
            ZoneLifecycleOutboxSnapshot outbox)
        {
            if (!ReferenceEquals(_proofRefreshCapability, capability) ||
                !ReferenceEquals(capability.Owner, this) || capability.BootstrapAttemptId != _bootstrapAttemptId ||
                capability.ProofRevision != _proofRevision ||
                capability.OwnerBindingRevision != _ownerBindingRevision ||
                !SameCheckpoint(capability.Checkpoint, _sidecar.CaptureCheckpointProof()) ||
                !SameOutbox(capability.Outbox, outbox) ||
                (_claim == null ? capability.Claim != null : !_claim.EqualsExact(capability.Claim)) ||
                (_acceptedRegistration == null ? capability.AcceptedRegistration != null :
                    !_acceptedRegistration.EqualsExact(capability.AcceptedRegistration)) ||
                !TryGetRecoveryProofRefreshState(out ZoneLifecycleRecoveryProofRefreshState state,
                    out ZoneOutboxLeaseProof lease) || state != capability.State ||
                !SameLease(lease, capability.RecoveryLease) ||
                lease.ExpiresUtc != capability.RecoveryLease.ExpiresUtc ||
                !RecoveryLeaseOwnershipMatches(lease)) return false;
            return true;
        }

        private bool TryGetRecoveryProofRefreshState(out ZoneLifecycleRecoveryProofRefreshState state,
            out ZoneOutboxLeaseProof lease)
        {
            state = default;
            lease = null;
            if (!_recovery || _bootstrapTerminal || _bootstrapAttemptId == null || _proofRevision <= 0)
                return false;
            if (_bootstrapPrepared)
            {
                if (_preparedLease == null || _preparedCheckpoint == null || _preparedOutbox == null ||
                    _claimPending || _claim != null || _bootstrapOffer != null) return false;
                state = ZoneLifecycleRecoveryProofRefreshState.Prepared;
                lease = CopyLease(_preparedLease);
                return true;
            }
            if (_bootstrapOffer == null) return false;
            if (_claimPending && _claim == null)
                state = ZoneLifecycleRecoveryProofRefreshState.ClaimPending;
            else if (!_claimPending && _claim != null)
                state = _checkpointPending ? ZoneLifecycleRecoveryProofRefreshState.CheckpointPending :
                    ZoneLifecycleRecoveryProofRefreshState.Claimed;
            else return false;
            lease = _bootstrapOffer.RecoveryLease;
            return true;
        }

        private bool RecoveryLeaseOwnershipMatches(ZoneOutboxLeaseProof expected) => expected != null &&
            _lease.IsCurrent && _lease.Mode == ZoneOutboxOwnershipMode.Recovery &&
            _lease.FencingToken == expected.FencingToken && Same(_lease.Identity, expected.Identity);

        /// <summary>
        /// Worker-only claim boundary. The opaque claim is created by the later P5 verified-response
        /// factory; this method rechecks the exact current Recovery lease and every frozen owner field.
        /// </summary>
        internal bool TryAcknowledgeRecoveryClaimFromWorker(ZoneLifecycleRecoveryClaimAcknowledgement claim)
        {
            if (claim == null) return false;
            lock (_gate)
            {
                EnsureOpen();
                if (_claim != null) return _claim.EqualsExact(claim) && RecoveryLeaseIsCurrent();
                if (!_claimPending || _bootstrapOffer == null || !RecoveryLeaseIsCurrent()) return false;
                ZoneLifecycleAuthorityRecord current = _sidecar.Current;
                ZoneLifecycleAuthorityCheckpointProof proof = _sidecar.CaptureCheckpointProof();
                string correlation = current.Correlations.TransferId.Length != 0 ? current.Correlations.TransferId : current.Correlations.RetirementId;
                if (claim.UserId != current.OriginalC2.UserId || claim.RecoveryId != current.Correlations.RecoveryId ||
                    claim.GatewayInstanceId != _bootstrapOffer.ExpectedGatewayInstanceId ||
                    claim.RoutingOwnerFencingToken != _bootstrapOffer.ExpectedRoutingOwnerFencingToken ||
                    claim.OriginalAuthorityKey != ZoneLifecycleRecoveryOriginalAuthorityKey.Compute(current.OriginalC2) ||
                    claim.OriginalAuthoritySha256 != ZoneLifecycleRecoveryOriginalAuthorityKey.ComputeSha256(current.OriginalC2) ||
                    claim.SidecarGeneration != proof.CurrentGeneration || claim.SidecarSha256 != proof.CurrentSha256 ||
                    claim.MainPhase != current.Phase.ToString() || claim.PermitPhase != current.PermitPhase.ToString() ||
                    claim.RecoveryRole != current.Role.ToString() || claim.OperationIntent != current.OperationIntent.ToString() ||
                    claim.RecoveryAction != current.RecoveryAction.ToString() || claim.CorrelationId != correlation)
                    return false;
                _claim = claim; _claimPending = false; _checkpointPending = false; return true;
            }
        }

        internal bool TryApplyVerifiedClaimAckFromWorker(ZoneLifecycleRecoveryVerifiedClaimAck acknowledgement,
            ZoneLifecycleOutboxSnapshot outbox)
        {
            if (acknowledgement == null || outbox == null) return false;
            lock (_gate)
            {
                EnsureOpen();
                if (_lastAcceptedAcknowledgement != null && _lastAcceptedAcknowledgement.EqualsExact(acknowledgement))
                    return CurrentAcceptedAcknowledgement(acknowledgement, outbox);
                if (!CanApplyVerifiedAcknowledgement(acknowledgement, outbox, true))
                    return false;
                return acknowledgement.CurrentRegistration.Issuer.TryBindAndApply(
                    acknowledgement.CurrentRegistration, acknowledgement.ResultRegistration, () =>
                {
                    if (!CanApplyVerifiedAcknowledgement(acknowledgement, outbox, true)) return false;
                    switch (acknowledgement.Kind)
                    {
                        case ZoneLifecycleRecoveryClaimAckKind.PreClaimRebind:
                            break;
                        case ZoneLifecycleRecoveryClaimAckKind.ClaimedSameOwnerRebind:
                            break;
                        default:
                            _claim = acknowledgement.Claim;
                            _claimPending = false;
                            _checkpointPending = false;
                            break;
                    }
                    _ownerBindingRevision = acknowledgement.OwnerBindingRevision;
                    _acceptedRegistrationCapability = acknowledgement.CurrentRegistration;
                    _acceptedRegistration = acknowledgement.ResultRegistration;
                    _lastAcceptedAcknowledgement = acknowledgement;
                    return true;
                });
            }
        }

        internal bool CanApplyVerifiedClaimAck(ZoneLifecycleRecoveryVerifiedClaimAck acknowledgement,
            ZoneLifecycleOutboxSnapshot outbox, bool refreshLease)
        {
            if (acknowledgement == null || outbox == null) return false;
            lock (_gate)
            {
                EnsureOpen();
                if (_lastAcceptedAcknowledgement != null && _lastAcceptedAcknowledgement.EqualsExact(acknowledgement))
                    return CurrentAcceptedAcknowledgement(acknowledgement, outbox, refreshLease);
                return CanApplyVerifiedAcknowledgement(acknowledgement, outbox, refreshLease);
            }
        }

        private bool CanApplyVerifiedAcknowledgement(ZoneLifecycleRecoveryVerifiedClaimAck acknowledgement,
            ZoneLifecycleOutboxSnapshot outbox, bool refreshLease)
        {
            if (acknowledgement == null || acknowledgement.Request == null ||
                _lastAcceptedRequest == null || !_lastAcceptedRequest.EqualsExact(acknowledgement.Request) ||
                !CurrentRequest(acknowledgement.Request, outbox, refreshLease) ||
                acknowledgement.CurrentRegistration == null ||
                !ReferenceEquals(acknowledgement.CurrentRegistration.Issuer, _registrationIssuer) ||
                !_registrationIssuer.IsCurrent(acknowledgement.CurrentRegistration) ||
                acknowledgement.ResultRegistration == null || _acceptedRegistration == null)
                return false;

            ZoneLifecycleRecoveryClaimAcknowledgement next = acknowledgement.Claim;
            bool sameOwner = acknowledgement.ResultRegistration.GatewayInstanceId ==
                    acknowledgement.Request.PreviousRegistration.GatewayInstanceId &&
                acknowledgement.ResultRegistration.RoutingOwnerFencingToken ==
                    acknowledgement.Request.PreviousRegistration.RoutingOwnerFencingToken;
            bool newerOwner = acknowledgement.ResultRegistration.RoutingOwnerFencingToken >
                acknowledgement.Request.PreviousRegistration.RoutingOwnerFencingToken;
            bool exactOwnerRevision = acknowledgement.OwnerBindingRevision == _ownerBindingRevision;
            bool nextOwnerRevision = _ownerBindingRevision != long.MaxValue &&
                acknowledgement.OwnerBindingRevision == _ownerBindingRevision + 1;

            if (acknowledgement.Kind == ZoneLifecycleRecoveryClaimAckKind.PreClaimRebind)
                return acknowledgement.Request.Kind == ZoneLifecycleRecoveryRequestKind.RecoveryOffer &&
                    _claimPending && _claim == null && next == null && EmptyPrevious(acknowledgement) &&
                    newerOwner && nextOwnerRevision;

            if (next == null || !ClaimMatchesCurrentAuthority(next) ||
                next.GatewayInstanceId != acknowledgement.ResultRegistration.GatewayInstanceId ||
                next.RoutingOwnerFencingToken != acknowledgement.ResultRegistration.RoutingOwnerFencingToken)
                return false;

            switch (acknowledgement.Kind)
            {
                case ZoneLifecycleRecoveryClaimAckKind.Create:
                    return acknowledgement.Request.Kind == ZoneLifecycleRecoveryRequestKind.RecoveryOffer &&
                        _claimPending && _claim == null && EmptyPrevious(acknowledgement) && sameOwner &&
                        exactOwnerRevision && next.RecoveryEpoch == 1 && next.ClaimVersion == 1;
                case ZoneLifecycleRecoveryClaimAckKind.Located:
                    return acknowledgement.Request.Kind == ZoneLifecycleRecoveryRequestKind.RecoveryOffer &&
                        _claimPending && _claim == null && EmptyPrevious(acknowledgement) &&
                        (sameOwner && exactOwnerRevision || newerOwner && nextOwnerRevision);
                case ZoneLifecycleRecoveryClaimAckKind.ClaimedSameOwnerRebind:
                    return acknowledgement.Request.Kind == ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer &&
                        _claim != null && _claim.EqualsExact(next) && PreviousMatches(acknowledgement, _claim) &&
                        sameOwner && exactOwnerRevision;
                case ZoneLifecycleRecoveryClaimAckKind.Takeover:
                    return KnownClaimRequest(acknowledgement.Request) && _claim != null &&
                        PreviousMatches(acknowledgement, _claim) && newerOwner && nextOwnerRevision &&
                        _claim.RecoveryEpoch != long.MaxValue && next.RecoveryEpoch == _claim.RecoveryEpoch + 1 &&
                        _claim.ClaimVersion != long.MaxValue && next.ClaimVersion == _claim.ClaimVersion + 1;
                case ZoneLifecycleRecoveryClaimAckKind.LocatedKnown:
                    return KnownClaimRequest(acknowledgement.Request) && _claim != null &&
                        PreviousMatches(acknowledgement, _claim) && newerOwner && nextOwnerRevision &&
                        _claim.RecoveryEpoch != long.MaxValue && _claim.ClaimVersion != long.MaxValue &&
                        next.RecoveryEpoch >= _claim.RecoveryEpoch + 1 && next.ClaimVersion >= _claim.ClaimVersion + 1 &&
                        (next.RecoveryEpoch > _claim.RecoveryEpoch + 1 || next.ClaimVersion > _claim.ClaimVersion + 1);
                case ZoneLifecycleRecoveryClaimAckKind.Checkpoint:
                    return acknowledgement.Request.Kind == ZoneLifecycleRecoveryRequestKind.CheckpointRequest &&
                        _claim != null && PreviousMatches(acknowledgement, _claim) && sameOwner && exactOwnerRevision &&
                        next.RecoveryEpoch == _claim.RecoveryEpoch && _claim.ClaimVersion != long.MaxValue &&
                        next.ClaimVersion == _claim.ClaimVersion + 1 && next.SidecarGeneration > _claim.SidecarGeneration;
                default:
                    return false;
            }
        }

        private static bool KnownClaimRequest(ZoneLifecycleRecoveryRequestSnapshot request) => request != null &&
            (request.Kind == ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer ||
             request.Kind == ZoneLifecycleRecoveryRequestKind.CheckpointRequest);

        private bool RecoveryLeaseIsCurrent()
        {
            if (!_lease.IsCurrent || !(_lease is IZoneOutboxAuthoritativeLease authoritative) ||
                !authoritative.TryRefreshAndCapture(TimeSpan.Zero, out ZoneOutboxLeaseProof current) || current == null)
                return false;
            ZoneOutboxLeaseProof expected = _bootstrapOffer?.RecoveryLease;
            return expected != null && expected.ExpiresUtc > _utcNow() && SameLease(current, expected) &&
                current.ExpiresUtc.Kind == DateTimeKind.Utc &&
                current.ExpiresUtc > _utcNow();
        }

        private bool PreparedStateMatches(ZoneLifecycleRecoveryBootstrapOwnerBinding owner,
            ZoneLifecycleOutboxSnapshot outbox, bool refreshLease, out ZoneOutboxLeaseProof currentLease)
        {
            currentLease = null;
            if (!_bootstrapPrepared || _bootstrapTerminal || _bootstrapPrepare == null ||
                _preparedCheckpoint == null || _preparedLease == null || _preparedOutbox == null ||
                !owner.ExpectedOriginalC2.Equals(_bootstrapPrepare.ExpectedOriginalC2) ||
                !_sidecar.Current.OriginalC2.Equals(_bootstrapPrepare.ExpectedOriginalC2) ||
                !SameOutbox(outbox, _preparedOutbox) ||
                !SameCheckpoint(_sidecar.CaptureCheckpointProof(), _preparedCheckpoint)) return false;
            if (refreshLease)
                return TryCaptureRecoveryLease(RecoveryBootstrapMinimumLeaseRemaining, out currentLease) &&
                    SameLease(currentLease, _preparedLease);
            if (!_lease.IsCurrent || _lease.Mode != ZoneOutboxOwnershipMode.Recovery ||
                _lease.FencingToken != _preparedLease.FencingToken ||
                !Same(_lease.Identity, _preparedLease.Identity) || _preparedLease.ExpiresUtc <= _utcNow()) return false;
            currentLease = CopyLease(_preparedLease);
            return true;
        }

        private bool CurrentBootstrapHello(ZoneLifecycleRecoveryRequestSnapshot hello) => hello != null &&
            _lastAcceptedRequest != null && _lastAcceptedRequest.EqualsExact(hello) &&
            hello.RequestSha256.Length != 0 && CurrentBootstrapHelloDraft(hello.Draft);

        private bool CurrentBootstrapHelloDraft(ZoneLifecycleRecoveryRequestDraft draft) => draft != null &&
            ReferenceEquals(_lastAcceptedRequestDraft, draft) &&
            draft.Kind == ZoneLifecycleRecoveryRequestKind.BootstrapHello && ReferenceEquals(draft.Owner, this) &&
            draft.BootstrapAttemptId == _bootstrapAttemptId && draft.ProofRevision == _proofRevision &&
            draft.OwnerBindingRevision == 0 && draft.PreviousRegistration == null && draft.RequestCapability == null &&
            SameCheckpoint(draft.Checkpoint, _preparedCheckpoint) && SameLease(draft.RecoveryLease, _preparedLease) &&
            SameOutbox(draft.Outbox, _preparedOutbox) && RecoveryLeaseMatches(_preparedLease, false);

        private bool CurrentRequest(ZoneLifecycleRecoveryRequestSnapshot request, ZoneLifecycleOutboxSnapshot outbox,
            bool refreshLease = true) => request != null && request.RequestSha256.Length != 0 &&
            CurrentRequestDraft(request.Draft, outbox, refreshLease);

        private bool CurrentRequestDraft(ZoneLifecycleRecoveryRequestDraft request,
            ZoneLifecycleOutboxSnapshot outbox, bool refreshLease = true)
        {
            if (request == null || !ReferenceEquals(request.Owner, this) || request.Kind == ZoneLifecycleRecoveryRequestKind.BootstrapHello ||
                request.BootstrapAttemptId != _bootstrapAttemptId || request.ProofRevision != _proofRevision ||
                request.OwnerBindingRevision != _ownerBindingRevision || request.PreviousRegistration == null ||
                _acceptedRegistration == null || !_acceptedRegistration.EqualsExact(request.PreviousRegistration) ||
                request.RequestCapability == null || !ReferenceEquals(request.RequestCapability.Issuer, _registrationIssuer) ||
                !_registrationIssuer.IsCurrent(request.RequestCapability) ||
                request.RequestCapability.IssuerRevision != request.RequestCapabilityRevision ||
                !SameCheckpoint(request.Checkpoint, _sidecar.CaptureCheckpointProof()) ||
                !SameOutbox(request.Outbox, outbox) || !RecoveryLeaseMatches(request.RecoveryLease, refreshLease)) return false;
            if (request.Kind == ZoneLifecycleRecoveryRequestKind.RecoveryOffer)
                return _claimPending && _claim == null && request.PreviousClaim == null;
            if (request.Kind == ZoneLifecycleRecoveryRequestKind.ClaimRecoveryOffer)
                return _claim != null && request.PreviousClaim != null && _claim.EqualsExact(request.PreviousClaim);
            return request.Kind == ZoneLifecycleRecoveryRequestKind.CheckpointRequest && _claim != null &&
                request.PreviousClaim != null && _claim.EqualsExact(request.PreviousClaim) && _checkpointPending;
        }

        private bool CurrentAcceptedAcknowledgement(ZoneLifecycleRecoveryVerifiedClaimAck acknowledgement,
            ZoneLifecycleOutboxSnapshot outbox, bool refreshLease = true)
        {
            if (_acceptedRegistration == null || _acceptedRegistrationCapability == null ||
                !_acceptedRegistration.EqualsExact(acknowledgement.ResultRegistration) ||
                !_registrationIssuer.IsCurrentBound(_acceptedRegistrationCapability, _acceptedRegistration) ||
                !ReferenceEquals(_acceptedRegistrationCapability, acknowledgement.CurrentRegistration) ||
                _ownerBindingRevision != acknowledgement.OwnerBindingRevision ||
                !SameOutbox(acknowledgement.Request.Outbox, outbox) ||
                !SameCheckpoint(_sidecar.CaptureCheckpointProof(), acknowledgement.Request.Checkpoint) ||
                !RecoveryLeaseMatches(acknowledgement.Request.RecoveryLease, refreshLease)) return false;
            if (acknowledgement.Kind == ZoneLifecycleRecoveryClaimAckKind.PreClaimRebind)
                return _claimPending && _claim == null && acknowledgement.Claim == null;
            return acknowledgement.Claim != null && _claim != null && _claim.EqualsExact(acknowledgement.Claim);
        }

        private bool RecoveryLeaseMatches(ZoneOutboxLeaseProof expected, bool refresh)
        {
            if (expected == null || expected.ExpiresUtc <= _utcNow() || !_lease.IsCurrent ||
                _lease.Mode != ZoneOutboxOwnershipMode.Recovery || _lease.FencingToken != expected.FencingToken ||
                !Same(_lease.Identity, expected.Identity))
                return false;
            if (!refresh) return true;
            if (!(_lease is IZoneOutboxAuthoritativeLease authoritative) ||
                !authoritative.TryRefreshAndCapture(TimeSpan.Zero, out ZoneOutboxLeaseProof current) || current == null)
                return false;
            return SameLease(current, expected) && current.ExpiresUtc == expected.ExpiresUtc &&
                current.ExpiresUtc.Kind == DateTimeKind.Utc && current.ExpiresUtc > _utcNow();
        }

        private bool ClaimMatchesCurrentAuthority(ZoneLifecycleRecoveryClaimAcknowledgement claim)
        {
            if (claim == null) return false;
            ZoneLifecycleAuthorityRecord current = _sidecar.Current;
            ZoneLifecycleAuthorityCheckpointProof proof = _sidecar.CaptureCheckpointProof();
            string correlation = current.Correlations.TransferId.Length != 0 ? current.Correlations.TransferId : current.Correlations.RetirementId;
            return claim.UserId == current.OriginalC2.UserId && claim.RecoveryId == current.Correlations.RecoveryId &&
                claim.OriginalAuthorityKey == ZoneLifecycleRecoveryOriginalAuthorityKey.Compute(current.OriginalC2) &&
                claim.OriginalAuthoritySha256 == ZoneLifecycleRecoveryOriginalAuthorityKey.ComputeSha256(current.OriginalC2) &&
                claim.SidecarGeneration == proof.CurrentGeneration && claim.SidecarSha256 == proof.CurrentSha256 &&
                claim.MainPhase == current.Phase.ToString() && claim.PermitPhase == current.PermitPhase.ToString() &&
                claim.RecoveryRole == current.Role.ToString() && claim.OperationIntent == current.OperationIntent.ToString() &&
                claim.RecoveryAction == current.RecoveryAction.ToString() && claim.CorrelationId == correlation;
        }

        private static bool EmptyPrevious(ZoneLifecycleRecoveryVerifiedClaimAck acknowledgement) =>
            acknowledgement.PreviousRecoveryEpoch == 0 && acknowledgement.PreviousClaimVersion == 0 &&
            acknowledgement.PreviousSidecarGeneration == 0 && acknowledgement.PreviousSidecarSha256.Length == 0;

        private static bool PreviousMatches(ZoneLifecycleRecoveryVerifiedClaimAck acknowledgement,
            ZoneLifecycleRecoveryClaimAcknowledgement previous) => previous != null &&
            acknowledgement.PreviousRecoveryEpoch == previous.RecoveryEpoch &&
            acknowledgement.PreviousClaimVersion == previous.ClaimVersion &&
            acknowledgement.PreviousSidecarGeneration == previous.SidecarGeneration &&
            acknowledgement.PreviousSidecarSha256 == previous.SidecarSha256;

        private bool TryCaptureRecoveryLease(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof)
        {
            proof = null;
            if (!_lease.IsCurrent || !(_lease is IZoneOutboxAuthoritativeLease authoritative) ||
                !authoritative.TryRefreshAndCapture(minimumRemaining, out ZoneOutboxLeaseProof value) || value == null ||
                value.Mode != ZoneOutboxOwnershipMode.Recovery || value.FencingToken != _lease.FencingToken ||
                !Same(value.Identity, _lease.Identity) || string.IsNullOrWhiteSpace(value.HolderId) ||
                string.IsNullOrWhiteSpace(value.RequestId) || value.ExpiresUtc.Kind != DateTimeKind.Utc ||
                value.ExpiresUtc - _utcNow() < minimumRemaining) return false;
            proof = CopyLease(value);
            return true;
        }

        private static bool SameCheckpoint(ZoneLifecycleAuthorityCheckpointProof left,
            ZoneLifecycleAuthorityCheckpointProof right) => left != null && right != null &&
            left.CurrentGeneration == right.CurrentGeneration && left.CurrentSha256 == right.CurrentSha256 &&
            ZoneLifecycleAuthorityValue.BytesEqual(left.CurrentBytes, right.CurrentBytes) &&
            left.HasPrevious == right.HasPrevious && (!left.HasPrevious ||
                left.PreviousGeneration == right.PreviousGeneration && left.PreviousSha256 == right.PreviousSha256 &&
                ZoneLifecycleAuthorityValue.BytesEqual(left.PreviousBytes, right.PreviousBytes));

        private static bool SameOutbox(ZoneLifecycleOutboxSnapshot left, ZoneLifecycleOutboxSnapshot right) =>
            left != null && right != null && left.Identity.Equals(right.Identity) &&
            left.SealState == right.SealState && left.LastIssuedSequence == right.LastIssuedSequence &&
            left.LastAcknowledgedSequence == right.LastAcknowledgedSequence && left.FinalSequence == right.FinalSequence;

        private static ZoneOutboxLeaseProof CopyLease(ZoneOutboxLeaseProof value) =>
            new ZoneOutboxLeaseProof(value.Identity, value.Mode, value.FencingToken,
                value.HolderId, value.RequestId, value.ExpiresUtc);

        private static bool SameLease(ZoneOutboxLeaseProof left, ZoneOutboxLeaseProof right) => left != null && right != null &&
            left.Mode == ZoneOutboxOwnershipMode.Recovery && right.Mode == ZoneOutboxOwnershipMode.Recovery &&
            left.FencingToken == right.FencingToken && left.HolderId == right.HolderId && left.RequestId == right.RequestId &&
            Same(left.Identity, right.Identity);

        private static bool Same(ZoneOutboxIdentity left, ZoneOutboxIdentity right) => left != null && right != null &&
            left.ZoneId == right.ZoneId && left.RuntimeGeneration == right.RuntimeGeneration &&
            left.UserId == right.UserId && left.SessionEpoch == right.SessionEpoch && left.PlacementId == right.PlacementId;

        internal void PersistFromPersistenceWorker(ZoneLifecycleAuthorityRecord next)
        {
            lock (_gate)
            {
                EnsureOpen();
                if (_bootstrapPrepared || _claimPending || _bootstrapTerminal)
                    throw new InvalidOperationException("Recovery bootstrap has no database mutation authority.");
                if (_recovery && _checkpointPending) throw new InvalidOperationException("The recovered current authority must be checkpointed before another generation is written.");
                _sidecar.Persist(next, _leaseAdapter);
                if (_recovery) _checkpointPending = true;
            }
        }

        internal bool AcknowledgeRecoveryCheckpoint(long generation, string sha256)
        {
            sha256 = ZoneLifecycleAuthorityValue.Hash(sha256, false, nameof(sha256));
            lock (_gate)
            {
                EnsureOpen();
                if (!_recovery || _bootstrapPrepared || _claimPending || _bootstrapTerminal) return false;
                ZoneLifecycleAuthorityCheckpointProof proof = _sidecar.CaptureCheckpointProof();
                if (proof.CurrentGeneration != generation || proof.CurrentSha256 != sha256) return false;
                _checkpointPending = false;
                return true;
            }
        }

        internal ZoneLifecycleMetadataRetirementOwnership TransferForRetirement(IZoneOutboxOwnershipLease lease)
        {
            lock (_gate)
            {
                EnsureOpen();
                if (_bootstrapPrepared || _claimPending || _bootstrapTerminal || _transferred || !ReferenceEquals(_lease, lease))
                    throw new InvalidOperationException("Exact metadata ownership is required.");
                _transferred = true;
                return new ZoneLifecycleMetadataRetirementOwnership(this, lease);
            }
        }

        /// <summary>Path of the sidecar this handle owns; valid until the handle is closed.</summary>
        internal string SidecarPath => _sidecar.StoragePath;

        internal void CloseAttached()
        {
            lock (_gate)
            {
                if (_closed || _transferred) return;
                _closed = true; _sidecar.Dispose();
            }
        }

        internal void CloseTransferred()
        {
            lock (_gate)
            {
                if (_closed) return;
                if (!_transferred) throw new InvalidOperationException("Metadata ownership was not transferred.");
                _closed = true; _sidecar.Dispose();
            }
        }

        private void EnsureOpen()
        {
            if (_closed) throw new ObjectDisposedException(nameof(ZoneLifecycleAuthorityHandle));
        }
    }

    /// <summary>One-shot ownership of the sidecar writer, metadata OS lock and detached placement lease.</summary>
    internal sealed class ZoneLifecycleMetadataRetirementOwnership : IDisposable
    {
        private readonly object _gate = new object();
        private ZoneLifecycleAuthorityHandle _authority;
        private IZoneOutboxOwnershipLease _lease;
        private ZonePlacementOutboxRuntime _runtime;
        private Placement _placement;
        internal ZoneLifecycleMetadataRetirementOwnership(ZoneLifecycleAuthorityHandle authority, IZoneOutboxOwnershipLease lease)
        { _authority = authority ?? throw new ArgumentNullException(nameof(authority)); _lease = lease ?? throw new ArgumentNullException(nameof(lease)); }

        internal ZoneLifecycleAuthorityRecord Current => RequireAuthority().Current;
        internal bool RecoveryCheckpointPending => RequireAuthority().RecoveryCheckpointPending;
        internal ZoneLifecycleAuthorityCheckpointProof CaptureCheckpointProof() => RequireAuthority().CaptureCheckpointProof();
        internal bool AcknowledgeRecoveryCheckpoint(long generation, string sha256) => RequireAuthority().AcknowledgeRecoveryCheckpoint(generation, sha256);

        internal void AttachRuntime(ZonePlacementOutboxRuntime runtime, Placement placement)
        {
            if (runtime == null || placement == null) throw new ArgumentNullException(runtime == null ? nameof(runtime) : nameof(placement));
            lock (_gate)
            {
                if (_authority == null || _runtime != null || _placement != null)
                    throw new InvalidOperationException("Retirement runtime ownership was already assigned.");
                _runtime = runtime; _placement = placement;
            }
        }

        internal bool TryGetRuntimePlacement(ZonePlacementOutboxRuntime runtime, out Placement placement)
            => TryGetRuntimePlacement(runtime, out placement, out _);

        internal bool TryGetRuntimePlacement(ZonePlacementOutboxRuntime runtime, out Placement placement,
            out bool recoveryCheckpointPending)
        {
            lock (_gate)
            {
                placement = _placement; recoveryCheckpointPending = false;
                if (_authority == null || _lease == null || !_lease.IsCurrent || !ReferenceEquals(_runtime, runtime) || placement == null)
                    return false;
                try { recoveryCheckpointPending = _authority.RecoveryCheckpointPending; }
                catch { placement = null; return false; }
                return true;
            }
        }

        internal void PersistFromPersistenceWorker(ZonePlacementOutboxRuntime runtime, Placement placement,
            ZoneLifecycleAuthorityRecord next)
        {
            ZoneLifecycleAuthorityHandle authority;
            lock (_gate)
            {
                if (_authority == null || _lease == null || !_lease.IsCurrent || !ReferenceEquals(_runtime, runtime) ||
                    !ReferenceEquals(_placement, placement))
                    throw new InvalidOperationException("Exact current retirement metadata ownership is required.");
                authority = _authority;
            }
            if (!ZoneLifecycleAuthorityValidator.IsLegalDescendant(authority.Current, next))
                throw new InvalidOperationException("Illegal retired lifecycle transition.");
            authority.PersistFromPersistenceWorker(next);
        }

        internal bool TryRefreshLeaseFromPersistenceWorker(ZonePlacementOutboxRuntime runtime, Placement placement,
            IZoneOutboxAuthoritativeLease expectedLease, TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof)
        {
            proof = null;
            lock (_gate)
            {
                if (_authority == null || !ReferenceEquals(_runtime, runtime) || !ReferenceEquals(_placement, placement) ||
                    !ReferenceEquals(_lease, expectedLease) || _lease.Mode != ZoneOutboxOwnershipMode.Active || !_lease.IsCurrent)
                    return false;
            }
            // Never hold the metadata gate over HTTP: main-loop snapshot/lifetime checks use it.
            // RemoteLease serializes IO and Dispose irreversibly invalidates current before waiting.
            if (!expectedLease.TryRefreshAndCapture(minimumRemaining, out ZoneOutboxLeaseProof captured)) return false;
            lock (_gate)
            {
                if (_authority == null || !ReferenceEquals(_runtime, runtime) || !ReferenceEquals(_placement, placement) ||
                    !ReferenceEquals(_lease, expectedLease) || !_lease.IsCurrent) return false;
                proof = captured; return true;
            }
        }

        public void Dispose()
        {
            ZoneLifecycleAuthorityHandle authority; IZoneOutboxOwnershipLease lease; ZonePlacementOutboxRuntime runtime;
            lock (_gate)
            {
                authority = _authority; lease = _lease; runtime = _runtime;
                if (authority == null) return;
                _authority = null; _lease = null; _runtime = null; _placement = null;
            }
            runtime?.CancelNormalCloseLease(authority.Current.OriginalC2, authority.Current.Correlations.RetirementId);
            try { authority.CloseTransferred(); } finally { lease.Dispose(); }
        }

        private ZoneLifecycleAuthorityHandle RequireAuthority()
        {
            lock (_gate) return _authority ?? throw new ObjectDisposedException(nameof(ZoneLifecycleMetadataRetirementOwnership));
        }
    }
}
