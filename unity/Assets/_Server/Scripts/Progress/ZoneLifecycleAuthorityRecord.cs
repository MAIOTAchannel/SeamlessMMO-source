using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.ZoneProgress
{
    internal enum ZoneLifecycleAuthorityRole : byte { Main = 1, TransferPrepared = 2 }
    internal enum ZoneLifecycleAuthorityPhase : byte
    {
        ReadyAuthorized = 1, CommitIntent = 2, Active = 3, DrainIntent = 4, Draining = 5,
        DrainReady = 6, LifecycleIntent = 7, LifecycleRecorded = 8, RetirementAccepted = 9,
        ReceiptReady = 10, Confirmed = 11
    }
    internal enum ZoneLifecyclePermitPhase : byte { None = 1, GrantIntent = 2, Granted = 3, ReleaseIntent = 4, Released = 5 }
    internal enum ZoneLifecycleOperationIntent : byte { None = 1, CancelPrepared = 2, Close = 3, Switch = 4 }
    internal enum ZoneLifecycleRecoveryAction : byte
    {
        None = 1, CancelPrepared = 2, RecoveredActiveForDrain = 3, RecoveryClose = 4
    }
    internal enum ZoneLifecycleOutboxSealState : byte { NeverOpened = 1, Open = 2, Sealed = 3 }
    internal enum ZoneLifecycleLeaseMode : byte { Active = 1, Recovery = 2 }

    internal sealed class ZoneLifecyclePlacementIdentity : IEquatable<ZoneLifecyclePlacementIdentity>
    {
        internal ZoneLifecyclePlacementIdentity(string zoneId, long zoneGeneration, string userId, long sessionEpoch, string placementId)
        {
            ZoneId = ZoneLifecycleAuthorityValue.Text(zoneId, nameof(zoneId));
            UserId = ZoneLifecycleAuthorityValue.Text(userId, nameof(userId));
            if (zoneGeneration <= 0 || sessionEpoch <= 0) throw new ArgumentOutOfRangeException();
            ZoneGeneration = zoneGeneration; SessionEpoch = sessionEpoch;
            PlacementId = ZoneLifecycleAuthorityValue.Guid(placementId, nameof(placementId));
        }
        internal string ZoneId { get; } internal long ZoneGeneration { get; } internal string UserId { get; }
        internal long SessionEpoch { get; } internal string PlacementId { get; }
        internal ZoneLifecyclePlacementIdentity Copy() => new ZoneLifecyclePlacementIdentity(ZoneId, ZoneGeneration, UserId, SessionEpoch, PlacementId);
        public bool Equals(ZoneLifecyclePlacementIdentity other) => other != null && ZoneId == other.ZoneId && ZoneGeneration == other.ZoneGeneration && UserId == other.UserId && SessionEpoch == other.SessionEpoch && PlacementId == other.PlacementId;
        public override bool Equals(object obj) => Equals(obj as ZoneLifecyclePlacementIdentity);
        public override int GetHashCode() => PlacementId.GetHashCode();
    }

    internal sealed class ZoneLifecycleFullC2 : IEquatable<ZoneLifecycleFullC2>
    {
        internal const int ProtocolVersionValue = 2;
        internal ZoneLifecycleFullC2(int protocolVersion, string sessionId, string userId, string authSessionId,
            long sessionEpoch, long consumerEpoch, string consumerClaimId, string gatewayInstanceId,
            long routingOwnerFencingToken, string placementId, string zoneId, string zoneName, long zoneGeneration,
            string admissionAttemptId, string admissionPurpose, string transferId)
        {
            if (protocolVersion != ProtocolVersionValue || sessionEpoch <= 0 || consumerEpoch <= 0 || routingOwnerFencingToken <= 0 || zoneGeneration <= 0) throw new ArgumentOutOfRangeException();
            ProtocolVersion = protocolVersion; SessionId = ZoneLifecycleAuthorityValue.Text(sessionId, nameof(sessionId)); UserId = ZoneLifecycleAuthorityValue.Text(userId, nameof(userId));
            AuthSessionId = ZoneLifecycleAuthorityValue.Guid(authSessionId, nameof(authSessionId)); SessionEpoch = sessionEpoch; ConsumerEpoch = consumerEpoch;
            ConsumerClaimId = ZoneLifecycleAuthorityValue.Guid(consumerClaimId, nameof(consumerClaimId)); GatewayInstanceId = ZoneLifecycleAuthorityValue.Text(gatewayInstanceId, nameof(gatewayInstanceId));
            RoutingOwnerFencingToken = routingOwnerFencingToken; PlacementId = ZoneLifecycleAuthorityValue.Guid(placementId, nameof(placementId)); ZoneId = ZoneLifecycleAuthorityValue.ZoneManagerId(zoneId, nameof(zoneId));
            ZoneName = ZoneLifecycleAuthorityValue.Text(zoneName, nameof(zoneName)); ZoneGeneration = zoneGeneration; AdmissionAttemptId = ZoneLifecycleAuthorityValue.Guid(admissionAttemptId, nameof(admissionAttemptId));
            if (admissionPurpose == "Initial" && transferId == string.Empty) { AdmissionPurpose = admissionPurpose; TransferId = string.Empty; }
            else if (admissionPurpose == "Transfer") { AdmissionPurpose = admissionPurpose; TransferId = ZoneLifecycleAuthorityValue.Guid(transferId, nameof(transferId)); }
            else throw new ArgumentException("Invalid admission purpose.");
        }
        internal int ProtocolVersion { get; } internal string SessionId { get; } internal string UserId { get; }
        internal string AuthSessionId { get; } internal long SessionEpoch { get; } internal long ConsumerEpoch { get; }
        internal string ConsumerClaimId { get; } internal string GatewayInstanceId { get; } internal long RoutingOwnerFencingToken { get; }
        internal string PlacementId { get; } internal string ZoneId { get; } internal string ZoneName { get; }
        internal long ZoneGeneration { get; } internal string AdmissionAttemptId { get; } internal string AdmissionPurpose { get; }
        internal string TransferId { get; }
        internal ZoneLifecycleFullC2 Copy() => new ZoneLifecycleFullC2(ProtocolVersion, SessionId, UserId, AuthSessionId, SessionEpoch, ConsumerEpoch, ConsumerClaimId, GatewayInstanceId, RoutingOwnerFencingToken, PlacementId, ZoneId, ZoneName, ZoneGeneration, AdmissionAttemptId, AdmissionPurpose, TransferId);
        internal ZoneLifecyclePlacementIdentity PlacementIdentity() => new ZoneLifecyclePlacementIdentity(ZoneId, ZoneGeneration, UserId, SessionEpoch, PlacementId);
        public bool Equals(ZoneLifecycleFullC2 o) => o != null && ProtocolVersion == o.ProtocolVersion && SessionId == o.SessionId && UserId == o.UserId && AuthSessionId == o.AuthSessionId && SessionEpoch == o.SessionEpoch && ConsumerEpoch == o.ConsumerEpoch && ConsumerClaimId == o.ConsumerClaimId && GatewayInstanceId == o.GatewayInstanceId && RoutingOwnerFencingToken == o.RoutingOwnerFencingToken && PlacementId == o.PlacementId && ZoneId == o.ZoneId && ZoneName == o.ZoneName && ZoneGeneration == o.ZoneGeneration && AdmissionAttemptId == o.AdmissionAttemptId && AdmissionPurpose == o.AdmissionPurpose && TransferId == o.TransferId;
        public override bool Equals(object obj) => Equals(obj as ZoneLifecycleFullC2);
        public override int GetHashCode() => PlacementId.GetHashCode();
    }

    internal sealed class ZoneLifecycleOriginalLease
    {
        internal ZoneLifecycleOriginalLease(ZoneLifecyclePlacementIdentity identity, ZoneLifecycleLeaseMode mode, long fencingToken)
        {
            Identity = identity?.Copy() ?? throw new ArgumentNullException(nameof(identity));
            if (!Enum.IsDefined(typeof(ZoneLifecycleLeaseMode), mode) || fencingToken <= 0) throw new ArgumentOutOfRangeException();
            Mode = mode; FencingToken = fencingToken;
        }
        internal ZoneLifecyclePlacementIdentity Identity { get; } internal ZoneLifecycleLeaseMode Mode { get; } internal long FencingToken { get; }
        internal ZoneLifecycleOriginalLease Copy() => new ZoneLifecycleOriginalLease(Identity, Mode, FencingToken);
    }

    internal sealed class ZoneLifecycleOutboxSnapshot
    {
        internal ZoneLifecycleOutboxSnapshot(ZoneLifecyclePlacementIdentity identity, ZoneLifecycleOutboxSealState sealState,
            long lastIssuedSequence, long lastAcknowledgedSequence, long finalSequence)
        {
            Identity = identity?.Copy() ?? throw new ArgumentNullException(nameof(identity));
            if (!Enum.IsDefined(typeof(ZoneLifecycleOutboxSealState), sealState) || lastIssuedSequence < 0 || lastAcknowledgedSequence < 0 || lastAcknowledgedSequence > lastIssuedSequence) throw new ArgumentOutOfRangeException();
            if (sealState == ZoneLifecycleOutboxSealState.NeverOpened && (lastIssuedSequence != 0 || lastAcknowledgedSequence != 0 || finalSequence != -1)) throw new ArgumentException("Never-opened outbox has state.");
            if (sealState == ZoneLifecycleOutboxSealState.Open && finalSequence != -1) throw new ArgumentException("Open outbox has a final sequence.");
            if (sealState == ZoneLifecycleOutboxSealState.Sealed && finalSequence != lastIssuedSequence) throw new ArgumentException("Sealed outbox final sequence differs.");
            SealState = sealState; LastIssuedSequence = lastIssuedSequence; LastAcknowledgedSequence = lastAcknowledgedSequence; FinalSequence = finalSequence;
        }
        internal ZoneLifecyclePlacementIdentity Identity { get; } internal ZoneLifecycleOutboxSealState SealState { get; }
        internal long LastIssuedSequence { get; } internal long LastAcknowledgedSequence { get; } internal long FinalSequence { get; }
        internal ZoneLifecycleOutboxSnapshot Copy() => new ZoneLifecycleOutboxSnapshot(Identity, SealState, LastIssuedSequence, LastAcknowledgedSequence, FinalSequence);
    }

    internal sealed class ZoneLifecycleCorrelations : IEquatable<ZoneLifecycleCorrelations>
    {
        internal ZoneLifecycleCorrelations(string recoveryId = "", string retirementId = "", string transferId = "", string handoffId = "", string handoffPayloadHash = "")
        {
            RecoveryId = ZoneLifecycleAuthorityValue.OptionalGuid(recoveryId, nameof(recoveryId)); RetirementId = ZoneLifecycleAuthorityValue.OptionalGuid(retirementId, nameof(retirementId));
            TransferId = ZoneLifecycleAuthorityValue.OptionalGuid(transferId, nameof(transferId)); HandoffId = ZoneLifecycleAuthorityValue.OptionalGuid(handoffId, nameof(handoffId));
            HandoffPayloadHash = ZoneLifecycleAuthorityValue.OptionalHash(handoffPayloadHash, false, nameof(handoffPayloadHash));
            bool any = TransferId.Length != 0 || HandoffId.Length != 0 || HandoffPayloadHash.Length != 0;
            if (any && (TransferId.Length == 0 || HandoffId.Length == 0 || HandoffPayloadHash.Length == 0)) throw new ArgumentException("Incomplete transfer correlation.");
        }
        internal string RecoveryId { get; } internal string RetirementId { get; } internal string TransferId { get; }
        internal string HandoffId { get; } internal string HandoffPayloadHash { get; } internal bool HasTransfer => TransferId.Length != 0;
        internal ZoneLifecycleCorrelations Copy() => new ZoneLifecycleCorrelations(RecoveryId, RetirementId, TransferId, HandoffId, HandoffPayloadHash);
        public bool Equals(ZoneLifecycleCorrelations o) => o != null && RecoveryId == o.RecoveryId && RetirementId == o.RetirementId && TransferId == o.TransferId && HandoffId == o.HandoffId && HandoffPayloadHash == o.HandoffPayloadHash;
        public override bool Equals(object obj) => Equals(obj as ZoneLifecycleCorrelations);
        public override int GetHashCode() => (RecoveryId + RetirementId + TransferId).GetHashCode();
    }

    internal sealed class ZoneLifecycleRetirementReceipt : IEquatable<ZoneLifecycleRetirementReceipt>
    {
        internal ZoneLifecycleRetirementReceipt(string operationId, string reason, long finalSequence, string receiptId)
        {
            OperationId = ZoneLifecycleAuthorityValue.Guid(operationId, nameof(operationId)); ReceiptId = ZoneLifecycleAuthorityValue.Guid(receiptId, nameof(receiptId));
            if (reason != "Close" && reason != "Switch" && reason != "CancelPrepared") throw new ArgumentException("Unknown lifecycle receipt reason.");
            if (finalSequence < 0) throw new ArgumentOutOfRangeException(nameof(finalSequence));
            Reason = reason; FinalSequence = finalSequence;
        }
        internal string OperationId { get; } internal string Reason { get; } internal long FinalSequence { get; } internal string ReceiptId { get; }
        internal ZoneLifecycleRetirementReceipt Copy() => new ZoneLifecycleRetirementReceipt(OperationId, Reason, FinalSequence, ReceiptId);
        public bool Equals(ZoneLifecycleRetirementReceipt o) => o != null && OperationId == o.OperationId && Reason == o.Reason && FinalSequence == o.FinalSequence && ReceiptId == o.ReceiptId;
        public override bool Equals(object obj) => Equals(obj as ZoneLifecycleRetirementReceipt);
        public override int GetHashCode() => ReceiptId.GetHashCode();
    }

    internal sealed class ZoneLifecycleGatherPermit : IEquatable<ZoneLifecycleGatherPermit>
    {
        internal const int MinimumFrozenRequestByteCount = 1;
        internal const int MaximumFrozenRequestByteCount = 32 * 1024;
        internal ZoneLifecycleGatherPermit(ZoneLifecycleFullC2 c2, string permitId, long commandEpoch, long sequence,
            string operation, string commandInputHash, int frozenRequestByteCount)
        {
            OriginalC2 = c2?.Copy() ?? throw new ArgumentNullException(nameof(c2)); PermitId = ZoneLifecycleAuthorityValue.Guid(permitId, nameof(permitId));
            if (commandEpoch <= 0 || sequence <= 0 || sequence == long.MaxValue || operation != "Gather" || frozenRequestByteCount < MinimumFrozenRequestByteCount || frozenRequestByteCount > MaximumFrozenRequestByteCount) throw new ArgumentOutOfRangeException();
            CommandEpoch = commandEpoch; Sequence = sequence; Operation = operation;
            CommandInputHash = ZoneLifecycleAuthorityValue.Hash(commandInputHash, true, nameof(commandInputHash)); FrozenRequestByteCount = frozenRequestByteCount;
        }
        internal ZoneLifecycleFullC2 OriginalC2 { get; } internal string PermitId { get; } internal long CommandEpoch { get; }
        internal long Sequence { get; } internal string Operation { get; } internal string CommandInputHash { get; } internal int FrozenRequestByteCount { get; }
        internal ZoneLifecycleGatherPermit Copy() => new ZoneLifecycleGatherPermit(OriginalC2, PermitId, CommandEpoch, Sequence, Operation, CommandInputHash, FrozenRequestByteCount);
        internal bool IsStrictlySubsequentTo(ZoneLifecycleGatherPermit old) => old != null && (CommandEpoch > old.CommandEpoch || CommandEpoch == old.CommandEpoch && Sequence > old.Sequence);
        public bool Equals(ZoneLifecycleGatherPermit o) => o != null && OriginalC2.Equals(o.OriginalC2) && PermitId == o.PermitId && CommandEpoch == o.CommandEpoch && Sequence == o.Sequence && Operation == o.Operation && CommandInputHash == o.CommandInputHash && FrozenRequestByteCount == o.FrozenRequestByteCount;
        public override bool Equals(object obj) => Equals(obj as ZoneLifecycleGatherPermit);
        public override int GetHashCode() => PermitId.GetHashCode();
    }

    internal sealed class ZoneLifecycleSignedHandoff : IEquatable<ZoneLifecycleSignedHandoff>
    {
        private readonly byte[] _canonicalBytes;
        internal ZoneLifecycleSignedHandoff(byte[] canonicalBytes, string mac)
        {
            _canonicalBytes = ZoneLifecycleAuthorityValue.Copy(canonicalBytes ?? throw new ArgumentNullException(nameof(canonicalBytes)));
            if (!ZoneLifecycleHandoffCanonical.TryDecode(_canonicalBytes, out string handoffId, out string transferId, out ZoneLifecycleFullC2 source, out ZoneLifecycleFullC2 destination)) throw new ArgumentException("Invalid canonical handoff.");
            HandoffId = handoffId; TransferId = transferId; Source = source; Destination = destination;
            PayloadHash = ZoneLifecycleAuthorityValue.LowerHex(ZoneLifecycleAuthorityValue.Sha256(_canonicalBytes));
            Mac = ZoneLifecycleAuthorityValue.Hash(mac, false, nameof(mac));
        }
        internal byte[] CanonicalBytes => ZoneLifecycleAuthorityValue.Copy(_canonicalBytes); internal string HandoffId { get; }
        internal string TransferId { get; } internal string PayloadHash { get; } internal string Mac { get; }
        internal ZoneLifecycleFullC2 Source { get; } internal ZoneLifecycleFullC2 Destination { get; }
        internal ZoneLifecycleSignedHandoff Copy() => new ZoneLifecycleSignedHandoff(_canonicalBytes, Mac);
        public bool Equals(ZoneLifecycleSignedHandoff o) => o != null && PayloadHash == o.PayloadHash && Mac == o.Mac && ZoneLifecycleAuthorityValue.BytesEqual(_canonicalBytes, o._canonicalBytes);
        public override bool Equals(object obj) => Equals(obj as ZoneLifecycleSignedHandoff);
        public override int GetHashCode() => PayloadHash.GetHashCode();
    }

    internal sealed class ZoneLifecycleAuthorityRecord
    {
        internal ZoneLifecycleAuthorityRecord(long generation, ZoneLifecycleAuthorityRole role, ZoneLifecycleAuthorityPhase phase,
            ZoneLifecyclePermitPhase permitPhase, ZoneLifecycleOperationIntent operationIntent, ZoneLifecycleRecoveryAction recoveryAction,
            ZoneLifecycleFullC2 originalC2, ZoneLifecycleOriginalLease originalLease, ZoneLifecycleOutboxSnapshot outbox,
            ZoneLifecycleCorrelations correlations, ZoneLifecycleRetirementReceipt receipt = null,
            ZoneLifecycleGatherPermit latestPermit = null, ZoneLifecycleSignedHandoff handoff = null)
        {
            if (generation <= 0) throw new ArgumentOutOfRangeException(nameof(generation));
            Generation = generation; Role = role; Phase = phase; PermitPhase = permitPhase; OperationIntent = operationIntent; RecoveryAction = recoveryAction;
            OriginalC2 = originalC2?.Copy() ?? throw new ArgumentNullException(nameof(originalC2)); OriginalLease = originalLease?.Copy() ?? throw new ArgumentNullException(nameof(originalLease));
            Outbox = outbox?.Copy() ?? throw new ArgumentNullException(nameof(outbox)); Correlations = correlations?.Copy() ?? throw new ArgumentNullException(nameof(correlations));
            Receipt = receipt?.Copy(); LatestPermit = latestPermit?.Copy(); Handoff = handoff?.Copy(); ZoneLifecycleAuthorityValidator.ValidateRecord(this);
        }
        internal long Generation { get; } internal ZoneLifecycleAuthorityRole Role { get; } internal ZoneLifecycleAuthorityPhase Phase { get; }
        internal ZoneLifecyclePermitPhase PermitPhase { get; } internal ZoneLifecycleOperationIntent OperationIntent { get; }
        internal ZoneLifecycleRecoveryAction RecoveryAction { get; } internal ZoneLifecycleFullC2 OriginalC2 { get; }
        internal ZoneLifecycleOriginalLease OriginalLease { get; } internal ZoneLifecycleOutboxSnapshot Outbox { get; }
        internal ZoneLifecycleCorrelations Correlations { get; } internal ZoneLifecycleRetirementReceipt Receipt { get; }
        internal ZoneLifecycleGatherPermit LatestPermit { get; } internal ZoneLifecycleSignedHandoff Handoff { get; }
    }

    internal static class ZoneLifecycleAuthorityValidator
    {
        internal static void ValidateRecord(ZoneLifecycleAuthorityRecord v)
        {
            if (v == null) throw new ArgumentNullException(nameof(v));
            if (!Enum.IsDefined(typeof(ZoneLifecycleAuthorityRole), v.Role) || !Enum.IsDefined(typeof(ZoneLifecycleAuthorityPhase), v.Phase) || !Enum.IsDefined(typeof(ZoneLifecyclePermitPhase), v.PermitPhase) || !Enum.IsDefined(typeof(ZoneLifecycleOperationIntent), v.OperationIntent) || !Enum.IsDefined(typeof(ZoneLifecycleRecoveryAction), v.RecoveryAction)) throw new ArgumentException("Unknown lifecycle state.");
            ZoneLifecyclePlacementIdentity expected = v.OriginalC2.PlacementIdentity();
            if (!expected.Equals(v.OriginalLease.Identity) || !expected.Equals(v.Outbox.Identity)) throw new ArgumentException("C2, lease and outbox identity differ.");
            if ((v.PermitPhase == ZoneLifecyclePermitPhase.None) != (v.LatestPermit == null) || v.LatestPermit != null && !v.LatestPermit.OriginalC2.Equals(v.OriginalC2)) throw new ArgumentException("Permit state differs from its exact C2.");
            if (v.Role == ZoneLifecycleAuthorityRole.TransferPrepared)
            {
                if (v.Phase != ZoneLifecycleAuthorityPhase.ReadyAuthorized || v.PermitPhase != ZoneLifecyclePermitPhase.None || v.OperationIntent != ZoneLifecycleOperationIntent.None || v.RecoveryAction != ZoneLifecycleRecoveryAction.None || v.Receipt != null || v.Handoff == null) throw new ArgumentException("Invalid TransferPrepared role.");
            }
            else
            {
                if (v.Phase is ZoneLifecycleAuthorityPhase.ReadyAuthorized or ZoneLifecycleAuthorityPhase.CommitIntent && v.PermitPhase != ZoneLifecyclePermitPhase.None) throw new ArgumentException("Permit before active authority.");
                if (v.Phase is ZoneLifecycleAuthorityPhase.DrainReady or ZoneLifecycleAuthorityPhase.LifecycleIntent or
                    ZoneLifecycleAuthorityPhase.LifecycleRecorded or ZoneLifecycleAuthorityPhase.RetirementAccepted or
                    ZoneLifecycleAuthorityPhase.ReceiptReady or ZoneLifecycleAuthorityPhase.Confirmed &&
                    v.PermitPhase is not (ZoneLifecyclePermitPhase.None or ZoneLifecyclePermitPhase.Released)) throw new ArgumentException("Unreleased permit after drain.");
            }
            ValidateIntent(v); ValidateOutbox(v); ValidateHandoff(v); ValidateReceipt(v);
        }

        internal static bool IsLegalDescendant(ZoneLifecycleAuthorityRecord old, ZoneLifecycleAuthorityRecord next)
        {
            if (old == null || next == null || next.Generation <= old.Generation) return false;
            try { ValidateRecord(next); } catch (ArgumentException) { return false; }
            if (!old.OriginalC2.Equals(next.OriginalC2) || !SameLease(old.OriginalLease, next.OriginalLease) || !old.Outbox.Identity.Equals(next.Outbox.Identity) || old.Phase == ZoneLifecycleAuthorityPhase.Confirmed) return false;
            if (!RolePhase(old, next) || !Action(old, next) || !Intent(old.OperationIntent, next.OperationIntent) || !OperationCorrelation(old, next) || !Receipt(old.Receipt, next.Receipt) || !Outbox(old.Outbox, next.Outbox) || !Permit(old, next)) return false;
            return old.Role != next.Role || old.Phase != next.Phase || old.PermitPhase != next.PermitPhase || old.OperationIntent != next.OperationIntent || old.RecoveryAction != next.RecoveryAction || !old.Correlations.Equals(next.Correlations) || !Equals(old.Receipt, next.Receipt) || !Equals(old.LatestPermit, next.LatestPermit) || !SameOutbox(old.Outbox, next.Outbox);
        }

        private static void ValidateIntent(ZoneLifecycleAuthorityRecord v)
        {
            bool retirement = v.Correlations.RetirementId.Length != 0;
            if (v.OperationIntent == ZoneLifecycleOperationIntent.None && (retirement || v.Receipt != null ||
                v.Phase is ZoneLifecycleAuthorityPhase.DrainIntent or ZoneLifecycleAuthorityPhase.Draining or
                    ZoneLifecycleAuthorityPhase.DrainReady or ZoneLifecycleAuthorityPhase.LifecycleIntent or
                    ZoneLifecycleAuthorityPhase.LifecycleRecorded or ZoneLifecycleAuthorityPhase.RetirementAccepted or
                    ZoneLifecycleAuthorityPhase.ReceiptReady or ZoneLifecycleAuthorityPhase.Confirmed)) throw new ArgumentException("Missing operation intent.");
            if (v.OperationIntent == ZoneLifecycleOperationIntent.CancelPrepared && (v.RecoveryAction != ZoneLifecycleRecoveryAction.CancelPrepared || v.Correlations.RecoveryId.Length == 0 || retirement || v.Correlations.HasTransfer)) throw new ArgumentException("Invalid cancel intent.");
            if (v.OperationIntent == ZoneLifecycleOperationIntent.Close && (!retirement || v.Correlations.HasTransfer)) throw new ArgumentException("Invalid Close intent.");
            if (v.OperationIntent == ZoneLifecycleOperationIntent.Switch && (!retirement || !v.Correlations.HasTransfer || v.Handoff == null)) throw new ArgumentException("Invalid Switch intent.");
            if (v.RecoveryAction == ZoneLifecycleRecoveryAction.CancelPrepared && v.OperationIntent != ZoneLifecycleOperationIntent.CancelPrepared) throw new ArgumentException("Cancel action differs.");
            if (v.RecoveryAction == ZoneLifecycleRecoveryAction.RecoveryClose && (v.OperationIntent != ZoneLifecycleOperationIntent.Close || v.Correlations.RecoveryId.Length == 0)) throw new ArgumentException("Recovery Close differs.");
            if (v.RecoveryAction == ZoneLifecycleRecoveryAction.RecoveredActiveForDrain && v.Correlations.RecoveryId.Length == 0) throw new ArgumentException("Recovery action lacks RecoveryId.");
        }

        private static void ValidateOutbox(ZoneLifecycleAuthorityRecord v)
        {
            if (v.Role == ZoneLifecycleAuthorityRole.TransferPrepared || v.Phase == ZoneLifecycleAuthorityPhase.ReadyAuthorized)
            {
                if (v.Outbox.SealState != ZoneLifecycleOutboxSealState.NeverOpened) throw new ArgumentException("Ready authority requires an unopened outbox.");
            }
            if (v.OperationIntent == ZoneLifecycleOperationIntent.CancelPrepared)
            {
                if (v.Outbox.SealState != ZoneLifecycleOutboxSealState.NeverOpened) throw new ArgumentException("Prepared cancel requires an unopened outbox.");
                return;
            }
            if (v.Phase is ZoneLifecycleAuthorityPhase.ReadyAuthorized or ZoneLifecycleAuthorityPhase.CommitIntent or ZoneLifecycleAuthorityPhase.Active)
            {
                if (v.Outbox.SealState == ZoneLifecycleOutboxSealState.Sealed) throw new ArgumentException("Active authority cannot be sealed before drain.");
            }
            if (v.Phase is ZoneLifecycleAuthorityPhase.DrainReady or ZoneLifecycleAuthorityPhase.LifecycleIntent or
                ZoneLifecycleAuthorityPhase.LifecycleRecorded or ZoneLifecycleAuthorityPhase.RetirementAccepted or
                ZoneLifecycleAuthorityPhase.ReceiptReady or ZoneLifecycleAuthorityPhase.Confirmed)
            {
                if (v.Outbox.SealState != ZoneLifecycleOutboxSealState.Sealed ||
                    v.Outbox.LastIssuedSequence != v.Outbox.LastAcknowledgedSequence ||
                    v.Outbox.LastIssuedSequence != v.Outbox.FinalSequence) throw new ArgumentException("Lifecycle authority requires the exact sealed outbox.");
            }
        }

        private static void ValidateHandoff(ZoneLifecycleAuthorityRecord v)
        {
            if ((v.Handoff == null) != !v.Correlations.HasTransfer) throw new ArgumentException("Transfer correlation and handoff differ.");
            if (v.Handoff == null) return;
            if (v.Handoff.TransferId != v.Correlations.TransferId || v.Handoff.HandoffId != v.Correlations.HandoffId || v.Handoff.PayloadHash != v.Correlations.HandoffPayloadHash) throw new ArgumentException("Handoff correlation differs.");
            if (v.Role == ZoneLifecycleAuthorityRole.TransferPrepared && !v.Handoff.Destination.Equals(v.OriginalC2)) throw new ArgumentException("Prepared handoff does not bind the destination C2.");
            if (v.Role == ZoneLifecycleAuthorityRole.Main && v.OperationIntent == ZoneLifecycleOperationIntent.Switch && !v.Handoff.Source.Equals(v.OriginalC2)) throw new ArgumentException("Switch handoff does not bind the source C2.");
            if (v.Role == ZoneLifecycleAuthorityRole.Main && v.OperationIntent != ZoneLifecycleOperationIntent.Switch && !v.Handoff.Source.Equals(v.OriginalC2) && !v.Handoff.Destination.Equals(v.OriginalC2)) throw new ArgumentException("Handoff does not bind this placement C2.");
        }

        private static void ValidateReceipt(ZoneLifecycleAuthorityRecord v)
        {
            bool required = v.Phase is ZoneLifecycleAuthorityPhase.ReceiptReady or ZoneLifecycleAuthorityPhase.Confirmed;
            if (required != (v.Receipt != null)) throw new ArgumentException("Receipt presence differs from phase.");
            if (v.Receipt == null) return;
            if (v.OperationIntent == ZoneLifecycleOperationIntent.CancelPrepared)
            {
                if (v.Receipt.OperationId != v.Correlations.RecoveryId || v.Receipt.Reason != "CancelPrepared" || v.Receipt.FinalSequence != 0 || v.Outbox.SealState != ZoneLifecycleOutboxSealState.NeverOpened) throw new ArgumentException("Prepared cancel receipt differs from operation.");
                return;
            }
            string reason = v.OperationIntent == ZoneLifecycleOperationIntent.Switch ? "Switch" : "Close";
            if (v.OperationIntent is not (ZoneLifecycleOperationIntent.Close or ZoneLifecycleOperationIntent.Switch) || v.Receipt.OperationId != v.Correlations.RetirementId || v.Receipt.Reason != reason || v.Outbox.SealState != ZoneLifecycleOutboxSealState.Sealed || v.Receipt.FinalSequence != v.Outbox.FinalSequence) throw new ArgumentException("Receipt differs from operation.");
        }

        private static bool RolePhase(ZoneLifecycleAuthorityRecord old, ZoneLifecycleAuthorityRecord next)
        {
            if (old.Role == ZoneLifecycleAuthorityRole.TransferPrepared) return next.Role == ZoneLifecycleAuthorityRole.Main && next.Phase == ZoneLifecycleAuthorityPhase.CommitIntent;
            if (next.Role != ZoneLifecycleAuthorityRole.Main) return false;
            if (old.Phase == next.Phase) return true;
            return old.Phase switch
            {
                ZoneLifecycleAuthorityPhase.ReadyAuthorized => next.Phase == ZoneLifecycleAuthorityPhase.CommitIntent || next.Phase == ZoneLifecycleAuthorityPhase.LifecycleIntent && next.OperationIntent == ZoneLifecycleOperationIntent.CancelPrepared,
                ZoneLifecycleAuthorityPhase.CommitIntent => next.Phase == ZoneLifecycleAuthorityPhase.Active || next.Phase == ZoneLifecycleAuthorityPhase.DrainIntent && next.RecoveryAction == ZoneLifecycleRecoveryAction.RecoveryClose,
                ZoneLifecycleAuthorityPhase.Active => next.Phase == ZoneLifecycleAuthorityPhase.DrainIntent,
                ZoneLifecycleAuthorityPhase.DrainIntent => next.Phase == ZoneLifecycleAuthorityPhase.Draining,
                ZoneLifecycleAuthorityPhase.Draining => next.Phase == ZoneLifecycleAuthorityPhase.DrainReady,
                ZoneLifecycleAuthorityPhase.DrainReady => next.Phase == ZoneLifecycleAuthorityPhase.LifecycleIntent,
                ZoneLifecycleAuthorityPhase.LifecycleIntent => next.Phase == ZoneLifecycleAuthorityPhase.LifecycleRecorded,
                ZoneLifecycleAuthorityPhase.LifecycleRecorded => next.Phase == ZoneLifecycleAuthorityPhase.RetirementAccepted,
                ZoneLifecycleAuthorityPhase.RetirementAccepted => next.Phase == ZoneLifecycleAuthorityPhase.ReceiptReady,
                ZoneLifecycleAuthorityPhase.ReceiptReady => next.Phase == ZoneLifecycleAuthorityPhase.Confirmed,
                _ => false
            };
        }

        private static bool Action(ZoneLifecycleAuthorityRecord old, ZoneLifecycleAuthorityRecord next)
        {
            if (old.RecoveryAction == next.RecoveryAction) return true;
            if (old.RecoveryAction == ZoneLifecycleRecoveryAction.None) return next.RecoveryAction is ZoneLifecycleRecoveryAction.CancelPrepared or ZoneLifecycleRecoveryAction.RecoveredActiveForDrain or ZoneLifecycleRecoveryAction.RecoveryClose;
            if (old.RecoveryAction == ZoneLifecycleRecoveryAction.RecoveredActiveForDrain) return next.RecoveryAction == ZoneLifecycleRecoveryAction.RecoveryClose;
            return false;
        }
        private static bool Intent(ZoneLifecycleOperationIntent old, ZoneLifecycleOperationIntent next) => old == next || old == ZoneLifecycleOperationIntent.None && next != ZoneLifecycleOperationIntent.None;
        private static bool OperationCorrelation(ZoneLifecycleAuthorityRecord old, ZoneLifecycleAuthorityRecord next)
        {
            if (Equals(old.Handoff, next.Handoff) && Correlations(old.Correlations, next.Correlations)) return true;
            if (ClearsIncomingTransfer(old, next)) return true;
            return IntroducesOutgoingSwitch(old, next);
        }
        private static bool ClearsIncomingTransfer(ZoneLifecycleAuthorityRecord old, ZoneLifecycleAuthorityRecord next) =>
            old.Role == ZoneLifecycleAuthorityRole.Main && next.Role == ZoneLifecycleAuthorityRole.Main &&
            old.Phase == ZoneLifecycleAuthorityPhase.CommitIntent && next.Phase == ZoneLifecycleAuthorityPhase.Active &&
            old.OperationIntent == ZoneLifecycleOperationIntent.None && next.OperationIntent == ZoneLifecycleOperationIntent.None &&
            old.RecoveryAction == ZoneLifecycleRecoveryAction.None && next.RecoveryAction == ZoneLifecycleRecoveryAction.None &&
            old.Correlations.RecoveryId.Length == 0 && old.Correlations.RetirementId.Length == 0 && old.Correlations.HasTransfer &&
            next.Correlations.RecoveryId.Length == 0 && next.Correlations.RetirementId.Length == 0 && !next.Correlations.HasTransfer &&
            old.Handoff != null && old.Handoff.Destination.Equals(old.OriginalC2) && next.Handoff == null &&
            old.Receipt == null && next.Receipt == null && SameOutbox(old.Outbox, next.Outbox);
        private static bool IntroducesOutgoingSwitch(ZoneLifecycleAuthorityRecord old, ZoneLifecycleAuthorityRecord next) =>
            old.Role == ZoneLifecycleAuthorityRole.Main && next.Role == ZoneLifecycleAuthorityRole.Main &&
            old.Phase == ZoneLifecycleAuthorityPhase.Active && next.Phase == ZoneLifecycleAuthorityPhase.DrainIntent &&
            old.OperationIntent == ZoneLifecycleOperationIntent.None && next.OperationIntent == ZoneLifecycleOperationIntent.Switch &&
            old.RecoveryAction == ZoneLifecycleRecoveryAction.None && next.RecoveryAction == ZoneLifecycleRecoveryAction.None &&
            old.Correlations.RecoveryId.Length == 0 && old.Correlations.RetirementId.Length == 0 && !old.Correlations.HasTransfer &&
            next.Correlations.RecoveryId.Length == 0 && next.Correlations.RetirementId.Length != 0 && next.Correlations.HasTransfer &&
            old.Handoff == null && next.Handoff != null && next.Handoff.Source.Equals(old.OriginalC2) &&
            old.Receipt == null && next.Receipt == null && SameOutbox(old.Outbox, next.Outbox);
        private static bool Correlations(ZoneLifecycleCorrelations old, ZoneLifecycleCorrelations next) => Stable(old.RecoveryId, next.RecoveryId) && Stable(old.RetirementId, next.RetirementId) && old.TransferId == next.TransferId && old.HandoffId == next.HandoffId && old.HandoffPayloadHash == next.HandoffPayloadHash;
        private static bool Receipt(ZoneLifecycleRetirementReceipt old, ZoneLifecycleRetirementReceipt next) => old == null || old.Equals(next);
        private static bool Outbox(ZoneLifecycleOutboxSnapshot old, ZoneLifecycleOutboxSnapshot next)
        {
            if (next.LastIssuedSequence < old.LastIssuedSequence || next.LastAcknowledgedSequence < old.LastAcknowledgedSequence) return false;
            if (old.SealState == ZoneLifecycleOutboxSealState.Open && next.SealState == ZoneLifecycleOutboxSealState.NeverOpened) return false;
            if (old.SealState == ZoneLifecycleOutboxSealState.Sealed && (next.SealState != ZoneLifecycleOutboxSealState.Sealed || next.FinalSequence != old.FinalSequence || next.LastIssuedSequence != old.LastIssuedSequence)) return false;
            return true;
        }
        private static bool Permit(ZoneLifecycleAuthorityRecord old, ZoneLifecycleAuthorityRecord next)
        {
            if (old.PermitPhase == next.PermitPhase) return Equals(old.LatestPermit, next.LatestPermit);
            if (old.PermitPhase == ZoneLifecyclePermitPhase.None && next.PermitPhase == ZoneLifecyclePermitPhase.GrantIntent)
                return NewPermitAllowed(next) && next.LatestPermit != null;
            if (old.PermitPhase == ZoneLifecyclePermitPhase.Released && next.PermitPhase == ZoneLifecyclePermitPhase.GrantIntent)
                return NewPermitAllowed(next) && next.LatestPermit != null && next.LatestPermit.PermitId != old.LatestPermit.PermitId && next.LatestPermit.IsStrictlySubsequentTo(old.LatestPermit);
            if (old.PermitPhase == ZoneLifecyclePermitPhase.GrantIntent && next.PermitPhase == ZoneLifecyclePermitPhase.ReleaseIntent)
                return next.RecoveryAction == ZoneLifecycleRecoveryAction.RecoveryClose && next.Correlations.RecoveryId.Length != 0 && Equals(old.LatestPermit, next.LatestPermit);
            bool adjacent = old.PermitPhase == ZoneLifecyclePermitPhase.GrantIntent && next.PermitPhase == ZoneLifecyclePermitPhase.Granted || old.PermitPhase == ZoneLifecyclePermitPhase.Granted && next.PermitPhase == ZoneLifecyclePermitPhase.ReleaseIntent || old.PermitPhase == ZoneLifecyclePermitPhase.ReleaseIntent && next.PermitPhase == ZoneLifecyclePermitPhase.Released;
            return adjacent && Equals(old.LatestPermit, next.LatestPermit);
        }
        private static bool NewPermitAllowed(ZoneLifecycleAuthorityRecord v) => v.Role == ZoneLifecycleAuthorityRole.Main && v.Phase == ZoneLifecycleAuthorityPhase.Active && v.RecoveryAction == ZoneLifecycleRecoveryAction.None;
        private static bool SameLease(ZoneLifecycleOriginalLease a, ZoneLifecycleOriginalLease b) => a.Identity.Equals(b.Identity) && a.Mode == b.Mode && a.FencingToken == b.FencingToken;
        private static bool Stable(string old, string next) => old.Length == 0 || old == next;
        private static bool SameOutbox(ZoneLifecycleOutboxSnapshot a, ZoneLifecycleOutboxSnapshot b) => a.SealState == b.SealState && a.LastIssuedSequence == b.LastIssuedSequence && a.LastAcknowledgedSequence == b.LastAcknowledgedSequence && a.FinalSequence == b.FinalSequence;
    }

    internal static class ZoneLifecycleAuthorityCodec
    {
        private const int Version = 1;
        private const int MaxText = ZoneLifecycleAuthorityValue.MaximumTextBytes;
        private const int MaxHandoff = ZoneLifecycleHandoffCanonical.MaximumEncodedBytes;
        internal static readonly int MaximumEncodedAuthorityRecordBytes = CalculateMaximumEncodedAuthorityRecordBytes();

        internal static int CalculateMaximumEncodedAuthorityRecordBytes()
        {
            checked
            {
                // ZoneId is stored as an opaque canonical string via Text (length-prefixed UTF-8, at most 36 bytes:
                // "D" is 36, "N" is 32), not Guid (16 raw bytes with no format tag). ZoneManager
                // issues zone ids in "N" format; Guid()'s fixed 16-byte round trip always decodes back to "D"
                // regardless of what was written, which would make a persisted "N" zone id (in C2) disagree with a
                // live "N" registration after a restart, and ZoneLifecycleRecoveryDiscovery's `c2.ZoneId != zoneId`
                // lineage check compares those two by plain string equality. Text never normalizes, so this never
                // happens for any format. 4 fixed-size guid fields remain (auth, claim, placement, attempt); zone id
                // is (4 + 36) instead of one of those 16-byte slots, i.e. +24 bytes versus the all-guid layout.
                int c2 = 4 + 4 * (4 + MaxText) + 4 * 16 + (4 + 36) + 4 * 8 + 1 + 1 + 16;
                // ZoneId is a canonical C2 UUID, encoded as 36 UTF-8 bytes in the placement identity (see above).
                int identity = (4 + 36) + (4 + MaxText) + 16 + 2 * 8;
                int lease = identity + 1 + 8;
                int outbox = identity + 1 + 3 * 8;
                int correlations = 4 * (1 + 16) + 1 + 32;
                int receipt = 1 + 16 + 1 + 8 + 16;
                int permit = 1 + c2 + 16 + 8 + 8 + 1 + 32 + 4;
                int handoff = 1 + 4 + MaxHandoff + 32;
                return 4 + 8 + 5 + c2 + lease + outbox + correlations + receipt + permit + handoff;
            }
        }

        internal static byte[] Encode(ZoneLifecycleAuthorityRecord v)
        {
            ZoneLifecycleAuthorityValidator.ValidateRecord(v);
            using MemoryStream s = new MemoryStream(); W.I32(s, Version); W.I64(s, v.Generation); W.B(s, (byte)v.Role); W.B(s, (byte)v.Phase); W.B(s, (byte)v.PermitPhase); W.B(s, (byte)v.OperationIntent); W.B(s, (byte)v.RecoveryAction);
            W.C2(s, v.OriginalC2); W.Identity(s, v.OriginalLease.Identity); W.B(s, (byte)v.OriginalLease.Mode); W.I64(s, v.OriginalLease.FencingToken);
            W.Identity(s, v.Outbox.Identity); W.B(s, (byte)v.Outbox.SealState); W.I64(s, v.Outbox.LastIssuedSequence); W.I64(s, v.Outbox.LastAcknowledgedSequence); W.I64(s, v.Outbox.FinalSequence);
            W.OptionalGuid(s, v.Correlations.RecoveryId); W.OptionalGuid(s, v.Correlations.RetirementId); W.OptionalGuid(s, v.Correlations.TransferId); W.OptionalGuid(s, v.Correlations.HandoffId); W.OptionalHash(s, v.Correlations.HandoffPayloadHash);
            W.B(s, v.Receipt == null ? (byte)0 : (byte)1); if (v.Receipt != null) { W.Guid(s, v.Receipt.OperationId); W.B(s, v.Receipt.Reason == "Close" ? (byte)1 : v.Receipt.Reason == "Switch" ? (byte)2 : (byte)3); W.I64(s, v.Receipt.FinalSequence); W.Guid(s, v.Receipt.ReceiptId); }
            W.B(s, v.LatestPermit == null ? (byte)0 : (byte)1); if (v.LatestPermit != null) { W.C2(s, v.LatestPermit.OriginalC2); W.Guid(s, v.LatestPermit.PermitId); W.I64(s, v.LatestPermit.CommandEpoch); W.I64(s, v.LatestPermit.Sequence); W.B(s, 1); W.Hash(s, v.LatestPermit.CommandInputHash, true); W.I32(s, v.LatestPermit.FrozenRequestByteCount); }
            W.B(s, v.Handoff == null ? (byte)0 : (byte)1); if (v.Handoff != null) { byte[] b = v.Handoff.CanonicalBytes; W.I32(s, b.Length); s.Write(b, 0, b.Length); W.Hash(s, v.Handoff.Mac, false); }
            byte[] encoded = s.ToArray(); if (encoded.Length > MaximumEncodedAuthorityRecordBytes) throw new InvalidOperationException("Derived authority bound was exceeded."); return encoded;
        }

        internal static bool TryDecode(byte[] bytes, out ZoneLifecycleAuthorityRecord value)
        {
            value = null; if (bytes == null || bytes.Length < 1 || bytes.Length > MaximumEncodedAuthorityRecordBytes) return false;
            try
            {
                R r = new R(bytes); if (r.I32() != Version) return false; long generation = r.I64();
                ZoneLifecycleAuthorityRole role = (ZoneLifecycleAuthorityRole)r.B(); ZoneLifecycleAuthorityPhase phase = (ZoneLifecycleAuthorityPhase)r.B(); ZoneLifecyclePermitPhase permitPhase = (ZoneLifecyclePermitPhase)r.B(); ZoneLifecycleOperationIntent intent = (ZoneLifecycleOperationIntent)r.B(); ZoneLifecycleRecoveryAction action = (ZoneLifecycleRecoveryAction)r.B();
                ZoneLifecycleFullC2 c2 = r.C2(); ZoneLifecycleOriginalLease lease = new ZoneLifecycleOriginalLease(r.Identity(), (ZoneLifecycleLeaseMode)r.B(), r.I64());
                ZoneLifecycleOutboxSnapshot outbox = new ZoneLifecycleOutboxSnapshot(r.Identity(), (ZoneLifecycleOutboxSealState)r.B(), r.I64(), r.I64(), r.I64());
                ZoneLifecycleCorrelations correlations = new ZoneLifecycleCorrelations(r.OptionalGuid(), r.OptionalGuid(), r.OptionalGuid(), r.OptionalGuid(), r.OptionalHash());
                ZoneLifecycleRetirementReceipt receipt = null; if (r.Presence() != 0) { string id = r.Guid(); byte reason = r.B(); if (reason is not (1 or 2 or 3)) throw new InvalidDataException(); receipt = new ZoneLifecycleRetirementReceipt(id, reason == 1 ? "Close" : reason == 2 ? "Switch" : "CancelPrepared", r.I64(), r.Guid()); }
                ZoneLifecycleGatherPermit permit = null; if (r.Presence() != 0) { ZoneLifecycleFullC2 pc2 = r.C2(); string id = r.Guid(); long epoch = r.I64(); long sequence = r.I64(); if (r.B() != 1) throw new InvalidDataException(); permit = new ZoneLifecycleGatherPermit(pc2, id, epoch, sequence, "Gather", r.Hash(true), r.I32()); }
                ZoneLifecycleSignedHandoff handoff = null; if (r.Presence() != 0) { int count = r.I32(); if (count < 1 || count > MaxHandoff) throw new InvalidDataException(); handoff = new ZoneLifecycleSignedHandoff(r.Bytes(count), r.Hash(false)); }
                if (!r.End) return false; value = new ZoneLifecycleAuthorityRecord(generation, role, phase, permitPhase, intent, action, c2, lease, outbox, correlations, receipt, permit, handoff); return true;
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidDataException || e is OverflowException || e is DecoderFallbackException || e is EncoderFallbackException) { return false; }
        }

        internal static byte[] EncodeIdentity(ZoneLifecyclePlacementIdentity identity) { using MemoryStream s = new MemoryStream(); W.Identity(s, identity); return s.ToArray(); }
        // Keep the durable filename compatible with ZoneOutboxStorageLocator's canonical identity encoding.
        internal static byte[] EncodeStorageIdentity(ZoneLifecyclePlacementIdentity identity) { using MemoryStream s = new MemoryStream(); W.Text(s, identity.ZoneId); W.I64(s, identity.ZoneGeneration); W.Text(s, identity.UserId); W.I64(s, identity.SessionEpoch); W.Text(s, identity.PlacementId); return s.ToArray(); }

        private static class W
        {
            internal static void B(Stream s, byte v) => s.WriteByte(v);
            internal static void I32(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
            internal static void I64(Stream s, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); s.Write(b); }
            internal static void Text(Stream s, string v) { byte[] b = new UTF8Encoding(false, true).GetBytes(ZoneLifecycleAuthorityValue.Text(v, nameof(v))); I32(s, b.Length); s.Write(b, 0, b.Length); }
            internal static void Guid(Stream s, string v) { byte[] b = System.Guid.ParseExact(ZoneLifecycleAuthorityValue.Guid(v, nameof(v)), "D").ToByteArray(); s.Write(b, 0, b.Length); }
            internal static void OptionalGuid(Stream s, string v) { B(s, v.Length == 0 ? (byte)0 : (byte)1); if (v.Length != 0) Guid(s, v); }
            internal static void Hash(Stream s, string v, bool upper) { ZoneLifecycleAuthorityValue.Hash(v, upper, nameof(v)); byte[] b = new byte[32]; for (int i = 0; i < 32; i++) b[i] = Convert.ToByte(v.Substring(i * 2, 2), 16); s.Write(b, 0, b.Length); }
            internal static void OptionalHash(Stream s, string v) { B(s, v.Length == 0 ? (byte)0 : (byte)1); if (v.Length != 0) Hash(s, v, false); }
            // ZoneId is stored as an opaque canonical string via Text, not Guid. ZoneManager issues zone ids in "N"
            // format (no dashes); every other guid field here is contractually "D". Guid(s,...)'s 16-byte round trip
            // always decodes back to "D" regardless of what was written, which would make a persisted "N" zone id
            // disagree with a live "N" registration by plain string equality after a restart (e.g.
            // ZoneLifecycleRecoveryDiscovery's `c2.ZoneId != zoneId` lineage check). Text never normalizes the
            // string, so the zone id this record was built with is exactly what comes back out. Identity() and C2()
            // both use Text for ZoneId so they can never disagree with each other on the same zone's id, either.
            internal static void Identity(Stream s, ZoneLifecyclePlacementIdentity v) { Text(s, v.ZoneId); I64(s, v.ZoneGeneration); Text(s, v.UserId); I64(s, v.SessionEpoch); Guid(s, v.PlacementId); }
            internal static void C2(Stream s, ZoneLifecycleFullC2 v) { I32(s, v.ProtocolVersion); Text(s, v.SessionId); Text(s, v.UserId); Guid(s, v.AuthSessionId); I64(s, v.SessionEpoch); I64(s, v.ConsumerEpoch); Guid(s, v.ConsumerClaimId); Text(s, v.GatewayInstanceId); I64(s, v.RoutingOwnerFencingToken); Guid(s, v.PlacementId); Text(s, v.ZoneId); Text(s, v.ZoneName); I64(s, v.ZoneGeneration); Guid(s, v.AdmissionAttemptId); B(s, v.AdmissionPurpose == "Initial" ? (byte)1 : (byte)2); OptionalGuid(s, v.TransferId); }
        }

        private sealed class R
        {
            private readonly byte[] _b; private int _o; internal R(byte[] b) { _b = b; } internal bool End => _o == _b.Length;
            internal byte B() { Need(1); return _b[_o++]; } internal byte Presence() { byte v = B(); if (v > 1) throw new InvalidDataException(); return v; }
            internal int I32() { Need(4); int v = BinaryPrimitives.ReadInt32BigEndian(_b.AsSpan(_o, 4)); _o += 4; return v; }
            internal long I64() { Need(8); long v = BinaryPrimitives.ReadInt64BigEndian(_b.AsSpan(_o, 8)); _o += 8; return v; }
            internal byte[] Bytes(int n) { Need(n); byte[] v = new byte[n]; Buffer.BlockCopy(_b, _o, v, 0, n); _o += n; return v; }
            internal string Text() { int n = I32(); if (n < 1 || n > MaxText) throw new InvalidDataException(); return ZoneLifecycleAuthorityValue.Text(new UTF8Encoding(false, true).GetString(Bytes(n)), "text"); }
            internal string Guid() { System.Guid id = new System.Guid(Bytes(16)); if (id == System.Guid.Empty) throw new InvalidDataException(); return id.ToString("D"); }
            internal string OptionalGuid() => Presence() == 0 ? string.Empty : Guid(); internal string OptionalHash() => Presence() == 0 ? string.Empty : Hash(false);
            internal string Hash(bool upper) => ZoneLifecycleAuthorityValue.Hex(Bytes(32), upper);
            internal ZoneLifecyclePlacementIdentity Identity() => new ZoneLifecyclePlacementIdentity(Text(), I64(), Text(), I64(), Guid());
            internal ZoneLifecycleFullC2 C2() { int protocol = I32(); string session = Text(); string user = Text(); string auth = Guid(); long se = I64(); long ce = I64(); string claim = Guid(); string gateway = Text(); long fence = I64(); string placement = Guid(); string zone = Text(); string zoneName = Text(); long zg = I64(); string attempt = Guid(); byte purpose = B(); string transfer = OptionalGuid(); if (purpose is not (1 or 2) || purpose == 1 && transfer.Length != 0 || purpose == 2 && transfer.Length == 0) throw new InvalidDataException(); return new ZoneLifecycleFullC2(protocol, session, user, auth, se, ce, claim, gateway, fence, placement, zone, zoneName, zg, attempt, purpose == 1 ? "Initial" : "Transfer", transfer); }
            private void Need(int n) { if (n < 0 || _o > _b.Length - n) throw new InvalidDataException(); }
        }
    }

    internal static class ZoneLifecycleHandoffCanonical
    {
        internal const int MaximumEncodedBytes = 12 * 1024;
        private const int MaximumCooldowns = 256;
        private const string Domain = "zone-transfer-skill-handoff-v1";
        internal static bool TryDecode(byte[] bytes, out string handoffId, out string transferId, out ZoneLifecycleFullC2 source, out ZoneLifecycleFullC2 destination)
        {
            handoffId = transferId = null; source = destination = null;
            if (bytes == null || bytes.Length < 1 || bytes.Length > MaximumEncodedBytes) return false;
            try
            {
                int o = 0; if (ReadText(bytes, ref o, 128) != Domain || ReadI32(bytes, ref o) != 1) return false;
                handoffId = ZoneLifecycleAuthorityValue.Guid(ReadText(bytes, ref o, 128), "handoffId"); transferId = ZoneLifecycleAuthorityValue.Guid(ReadText(bytes, ref o, 128), "transferId");
                source = ReadC2(bytes, ref o); destination = ReadC2(bytes, ref o); int count = ReadI32(bytes, ref o); if (count < 0 || count > MaximumCooldowns) return false;
                string previous = string.Empty;
                for (int i = 0; i < count; i++) { string skill = ZoneLifecycleAuthorityValue.Text(ReadText(bytes, ref o, 128), "skillId"); long remaining = ReadI64(bytes, ref o); if (string.CompareOrdinal(previous, skill) >= 0 || remaining < 0 || remaining > 3_600_000) return false; previous = skill; }
                return o == bytes.Length && source.SessionId == destination.SessionId && source.UserId == destination.UserId && source.AuthSessionId == destination.AuthSessionId && source.SessionEpoch == destination.SessionEpoch && source.ConsumerEpoch == destination.ConsumerEpoch && source.ConsumerClaimId == destination.ConsumerClaimId && source.GatewayInstanceId == destination.GatewayInstanceId && source.RoutingOwnerFencingToken == destination.RoutingOwnerFencingToken && source.PlacementId != destination.PlacementId && destination.AdmissionPurpose == "Transfer" && destination.TransferId == transferId;
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidDataException || e is DecoderFallbackException) { return false; }
        }
        private static ZoneLifecycleFullC2 ReadC2(byte[] b, ref int o) => new ZoneLifecycleFullC2(ReadI32(b, ref o), ReadText(b, ref o, 128), ReadText(b, ref o, 128), ReadText(b, ref o, 128), ReadI64(b, ref o), ReadI64(b, ref o), ReadText(b, ref o, 128), ReadText(b, ref o, 128), ReadI64(b, ref o), ReadText(b, ref o, 128), ReadText(b, ref o, 128), ReadText(b, ref o, 128), ReadI64(b, ref o), ReadText(b, ref o, 128), ReadText(b, ref o, 128), ReadOptionalText(b, ref o, 128));
        private static string ReadText(byte[] b, ref int o, int max) { string value = ReadOptionalText(b, ref o, max); if (value.Length == 0) throw new InvalidDataException(); return value; }
        private static string ReadOptionalText(byte[] b, ref int o, int max) { int n = ReadI32(b, ref o); if (n < 0 || n > max || o > b.Length - n) throw new InvalidDataException(); string v = new UTF8Encoding(false, true).GetString(b, o, n); o += n; return v; }
        private static int ReadI32(byte[] b, ref int o) { if (o > b.Length - 4) throw new InvalidDataException(); int v = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(o, 4)); o += 4; return v; }
        private static long ReadI64(byte[] b, ref int o) { if (o > b.Length - 8) throw new InvalidDataException(); long v = BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(o, 8)); o += 8; return v; }
    }

    internal static class ZoneLifecycleAuthorityValue
    {
        internal const int MaximumTextBytes = 128;
        internal static string Text(string v, string name) { if (string.IsNullOrWhiteSpace(v)) throw new ArgumentException("Text required.", name); try { if (new UTF8Encoding(false, true).GetByteCount(v) > MaximumTextBytes) throw new ArgumentException("Text too long.", name); } catch (EncoderFallbackException) { throw new ArgumentException("Invalid UTF-16.", name); } return v; }
        internal static string Guid(string v, string name) { if (!System.Guid.TryParseExact(v, "D", out System.Guid id) || id == System.Guid.Empty || id.ToString("D") != v) throw new ArgumentException("Canonical UUID required.", name); return v; }
        internal static string OptionalGuid(string v, string name) { if (v == null) throw new ArgumentNullException(name); return v.Length == 0 ? v : Guid(v, name); }
        // ZoneManager が発番する zone id は "N" 形式。Gateway 側(RemoteZonePlacementAdmissionBridge.CanonicalZoneManagerId /
        // GatewayControlPackets.HasValidAdmissionTuple)と同じ契約で、D/N どちらの正準表記も受ける。他の GUID(PlacementId,
        // AuthSessionId, ConsumerClaimId, AdmissionAttemptId, TransferId 等)は Guid(...) のまま D 固定とする。
        internal static bool IsCanonicalZoneManagerId(string v) =>
            (System.Guid.TryParseExact(v, "D", out System.Guid d) && d != System.Guid.Empty && d.ToString("D") == v) ||
            (System.Guid.TryParseExact(v, "N", out System.Guid n) && n != System.Guid.Empty && n.ToString("N") == v);
        internal static string ZoneManagerId(string v, string name) { if (!IsCanonicalZoneManagerId(v)) throw new ArgumentException("Canonical zone id (D or N) required.", name); return v; }
        internal static string Hash(string v, bool upper, string name) { if (v == null || v.Length != 64) throw new ArgumentException("SHA-256 required.", name); foreach (char c in v) if (!((c >= '0' && c <= '9') || (upper ? c >= 'A' && c <= 'F' : c >= 'a' && c <= 'f'))) throw new ArgumentException("Canonical SHA-256 required.", name); return v; }
        internal static string OptionalHash(string v, bool upper, string name) { if (v == null) throw new ArgumentNullException(name); return v.Length == 0 ? v : Hash(v, upper, name); }
        internal static byte[] Copy(byte[] b) { byte[] v = new byte[b.Length]; Buffer.BlockCopy(b, 0, v, 0, b.Length); return v; }
        internal static byte[] Sha256(byte[] b) { using SHA256 h = SHA256.Create(); return h.ComputeHash(b); }
        internal static bool BytesEqual(byte[] a, byte[] b) => a != null && b != null && CryptographicOperations.FixedTimeEquals(a, b);
        internal static string LowerHex(byte[] b) => Hex(b, false);
        internal static string Hex(byte[] b, bool upper) { StringBuilder s = new StringBuilder(b.Length * 2); string format = upper ? "X2" : "x2"; foreach (byte v in b) s.Append(v.ToString(format)); return s.ToString(); }
    }

    /// <summary>Single canonical locator shared by Zone bootstrap and Progress recovery claims.</summary>
    internal static class ZoneLifecycleRecoveryOriginalAuthorityKey
    {
        internal const string Prefix = "lifecycle-recovery-original-v1:";
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static string Compute(ZoneLifecycleFullC2 value) => Prefix + ComputeSha256(value);
        internal static string ComputeSha256(ZoneLifecycleFullC2 value)
        {
            if (value == null) throw new ArgumentNullException(nameof(value));
            using (var stream = new MemoryStream())
            {
                Write(stream, "lifecycle-recovery-original-authority-v1"); Write(stream, value.ProtocolVersion);
                Write(stream, value.SessionId); Write(stream, value.UserId); Write(stream, value.AuthSessionId);
                Write(stream, value.SessionEpoch); Write(stream, value.ConsumerEpoch); Write(stream, value.ConsumerClaimId);
                Write(stream, value.GatewayInstanceId); Write(stream, value.RoutingOwnerFencingToken);
                Write(stream, value.PlacementId); Write(stream, value.ZoneId); Write(stream, value.ZoneName);
                Write(stream, value.ZoneGeneration); Write(stream, value.AdmissionAttemptId);
                Write(stream, value.AdmissionPurpose); Write(stream, value.TransferId);
                return ZoneLifecycleAuthorityValue.LowerHex(ZoneLifecycleAuthorityValue.Sha256(stream.ToArray()));
            }
        }
        private static void Write(Stream stream, string value)
        {
            byte[] bytes = StrictUtf8.GetBytes(value); Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length); stream.Write(length); stream.Write(bytes);
        }
        private static void Write(Stream stream, int value)
        { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(bytes, value); stream.Write(bytes); }
        private static void Write(Stream stream, long value)
        { Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(bytes, value); stream.Write(bytes); }
    }
}
