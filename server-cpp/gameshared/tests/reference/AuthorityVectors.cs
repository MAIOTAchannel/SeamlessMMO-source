using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;

static class AuthorityVectors
{
    private const string Id = AdditionalVectors.Id, Other = AdditionalVectors.Other;
    private const string ZoneN = "abcdef010102030405061234567890ab";
    private static readonly string LowerHash = new('a', 64);
    private static readonly string UpperHash = new('A', 64);

    internal static object WireNames()
    {
        static object[] Names<T>() where T : struct, Enum =>
            Enum.GetValues<T>().Select(v => (object)new { Value = Convert.ToInt32(v), Name = v.ToString() }).ToArray();
        var cases = new[] {
            new ZoneLifecycleCorrelations(), new ZoneLifecycleCorrelations(retirementId: Id),
            new ZoneLifecycleCorrelations(transferId: Other, handoffId: Id, handoffPayloadHash: LowerHash),
            new ZoneLifecycleCorrelations(retirementId: Id, transferId: Other, handoffId: Id, handoffPayloadHash: LowerHash)
        };
        return new {
            AuthorityPhase = Names<ZoneLifecycleAuthorityPhase>(), PermitPhase = Names<ZoneLifecyclePermitPhase>(),
            AuthorityRole = Names<ZoneLifecycleAuthorityRole>(), OperationIntent = Names<ZoneLifecycleOperationIntent>(),
            RecoveryAction = Names<ZoneLifecycleRecoveryAction>(),
            Correlations = cases.Select(c => new {
                c.TransferId, c.RetirementId,
                Expected = c.TransferId.Length != 0 ? c.TransferId : c.RetirementId
            })
        };
    }
    internal static object Cases()
    {
        var valid = new List<object>();
        var invalid = new List<object>();
        var truncations = new List<object>();
        var records = new Dictionary<string, ZoneLifecycleAuthorityRecord>();
        int maximum = ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes;
        ZoneLifecycleFullC2 Full(string session = "session", string user = "user", string zone = Id,
            string name = "zone-name", bool destination = false) =>
            new(2, session, user, Id, 1, 2, Id, "gateway", 3, destination ? Other : Id,
                zone, name, destination ? 2 : 1, destination ? Other : Id, destination ? "Transfer" : "Initial", destination ? Other : "");
        ZoneTransferAdmissionTuple Tuple(ZoneLifecycleFullC2 t) =>
            new(t.ProtocolVersion, t.SessionId, t.UserId, t.AuthSessionId, t.SessionEpoch, t.ConsumerEpoch, t.ConsumerClaimId,
                t.GatewayInstanceId, t.RoutingOwnerFencingToken, t.PlacementId, t.ZoneId, t.ZoneName, t.ZoneGeneration,
                t.AdmissionAttemptId, t.AdmissionPurpose, t.TransferId);
        var source = Full();
        var dest = Full(zone: ZoneN, destination: true);
        var transfer = new ZoneTransferSkillHandoffPayload(Id, Other, Tuple(source), Tuple(dest),
            new[] { new ZoneTransferSkillCooldown("a", 0), new ZoneTransferSkillCooldown("🌿", 3_600_000) });
        var handoff = new ZoneLifecycleSignedHandoff(transfer.CanonicalBytes(), LowerHash);

        ZoneLifecycleAuthorityRecord Record(ZoneLifecycleFullC2 c2, ZoneLifecycleAuthorityPhase phase,
            ZoneLifecycleOperationIntent intent = ZoneLifecycleOperationIntent.None,
            ZoneLifecycleOutboxSealState seal = ZoneLifecycleOutboxSealState.NeverOpened,
            ZoneLifecyclePermitPhase permitPhase = ZoneLifecyclePermitPhase.None,
            ZoneLifecycleAuthorityRole role = ZoneLifecycleAuthorityRole.Main,
            ZoneLifecycleRecoveryAction action = ZoneLifecycleRecoveryAction.None, ZoneLifecycleSignedHandoff? signed = null,
            ZoneLifecycleRetirementReceipt? receipt = null, long generation = 1, int frozen = 1,
            long issued = 0, long ack = 0, long permitSequence = 3, ZoneLifecycleLeaseMode mode = ZoneLifecycleLeaseMode.Active)
        {
            var identity = c2.PlacementIdentity();
            bool cancel = intent == ZoneLifecycleOperationIntent.CancelPrepared;
            string retirement = intent is ZoneLifecycleOperationIntent.Close or ZoneLifecycleOperationIntent.Switch ? Id : "";
            var correlations = new ZoneLifecycleCorrelations(cancel || action != ZoneLifecycleRecoveryAction.None ? Other : "",
                retirement, signed?.TransferId ?? "", signed?.HandoffId ?? "", signed?.PayloadHash ?? "");
            var outbox = new ZoneLifecycleOutboxSnapshot(identity, seal, issued, ack,
                seal == ZoneLifecycleOutboxSealState.Sealed ? issued : -1);
            var permit = permitPhase == ZoneLifecyclePermitPhase.None ? null :
                new ZoneLifecycleGatherPermit(c2, Id, long.MaxValue, permitSequence, "Gather", UpperHash, frozen);
            return new(generation, role, phase, permitPhase, intent, action, c2, new(identity, mode, long.MaxValue),
                outbox, correlations, receipt, permit, signed);
        }

        byte[] Add(string name, ZoneLifecycleAuthorityRecord record)
        {
            records.Add(name, record);
            byte[] bytes = ZoneLifecycleAuthorityCodec.Encode(record);
            if (!ZoneLifecycleAuthorityCodec.TryDecode(bytes, out var decoded) ||
                !bytes.AsSpan().SequenceEqual(ZoneLifecycleAuthorityCodec.Encode(decoded)))
                throw new InvalidOperationException(name);
            valid.Add(new { Name = name, Hex = Convert.ToHexString(bytes), record.Generation, Phase = (int)record.Phase,
                record.OriginalC2.ZoneId, record.OriginalC2.SessionId, record.OriginalC2.UserId, record.OriginalC2.ZoneName,
                record.Outbox.LastIssuedSequence, record.Outbox.LastAcknowledgedSequence, record.Outbox.FinalSequence,
                Receipt = record.Receipt?.Reason, Permit = record.LatestPermit?.FrozenRequestByteCount, Handoff = record.Handoff?.PayloadHash,
                Identity = Convert.ToHexString(ZoneLifecycleAuthorityCodec.EncodeIdentity(record.OriginalLease.Identity)),
                StorageIdentity = Convert.ToHexString(ZoneLifecycleAuthorityCodec.EncodeStorageIdentity(record.OriginalLease.Identity)) });
            return bytes;
        }
        string Error(byte[] bytes)
        {
            string? exception = null;
            void Observe(object? sender, FirstChanceExceptionEventArgs args) { exception = args.Exception.GetType().Name; }
            AppDomain.CurrentDomain.FirstChanceException += Observe;
            try {
                if (ZoneLifecycleAuthorityCodec.TryDecode(bytes, out _)) throw new InvalidOperationException("Mutated authority was valid");
            } finally { AppDomain.CurrentDomain.FirstChanceException -= Observe; }
            if (exception != null) return exception;
            if (bytes.Length == 0 || bytes.Length > maximum) return "Size";
            return BinaryPrimitives.ReadInt32BigEndian(bytes) == 1 ? "TrailingBytes" : "Version";
        }
        void Reject(string name, byte[] bytes) =>
            invalid.Add(new { Name = name, Hex = Convert.ToHexString(bytes), Kind = Error(bytes) });
        void Change(string name, byte[] bytes, int offset, params byte[] value)
        {
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            var copy = (byte[])bytes.Clone();
            value.CopyTo(copy, offset);
            Reject(name, copy);
        }
        void CutAll(string name, byte[] bytes)
        {
            truncations.Add(new { Name = name, Kinds = Enumerable.Range(0, bytes.Length).Select(n => Error(bytes[..n])).ToArray() });
        }

        byte[] ready = Add("ready", Record(source, ZoneLifecycleAuthorityPhase.ReadyAuthorized));
        Add("commit", Record(source, ZoneLifecycleAuthorityPhase.CommitIntent));
        Add("active-min-permit", Record(source, ZoneLifecycleAuthorityPhase.Active, seal: ZoneLifecycleOutboxSealState.Open,
            permitPhase: ZoneLifecyclePermitPhase.GrantIntent));
        byte[] active = Add("active-unicode-maximums", Record(Full("é🌿", new string('u', 128), ZoneN, "zone\0name"),
            ZoneLifecycleAuthorityPhase.Active, seal: ZoneLifecycleOutboxSealState.Open, permitPhase: ZoneLifecyclePermitPhase.Granted,
            generation: long.MaxValue, frozen: 32768, issued: long.MaxValue, ack: long.MaxValue - 1,
            permitSequence: long.MaxValue - 1, mode: ZoneLifecycleLeaseMode.Recovery));
        for (int i = 4; i <= 11; i++) {
            var phase = (ZoneLifecycleAuthorityPhase)i;
            var seal = i >= 6 ? ZoneLifecycleOutboxSealState.Sealed : ZoneLifecycleOutboxSealState.Open;
            Add("close-" + phase, Record(source, phase, ZoneLifecycleOperationIntent.Close, seal,
                i >= 6 ? ZoneLifecyclePermitPhase.Released : ZoneLifecyclePermitPhase.ReleaseIntent, issued: 8, ack: i >= 6 ? 8 : 4,
                receipt: i >= 10 ? new(Id, "Close", 8, Other) : null));
        }
        Add("transfer-prepared", Record(dest, ZoneLifecycleAuthorityPhase.ReadyAuthorized,
            role: ZoneLifecycleAuthorityRole.TransferPrepared, signed: handoff));
        Add("transfer-commit", Record(dest, ZoneLifecycleAuthorityPhase.CommitIntent, signed: handoff));
        byte[] switched = Add("switch-with-all-optionals", Record(source, ZoneLifecycleAuthorityPhase.ReceiptReady,
            ZoneLifecycleOperationIntent.Switch, ZoneLifecycleOutboxSealState.Sealed, ZoneLifecyclePermitPhase.Released,
            signed: handoff, receipt: new(Id, "Switch", 0, Other)));
        Add("cancel-receipt", Record(source, ZoneLifecycleAuthorityPhase.Confirmed, ZoneLifecycleOperationIntent.CancelPrepared,
            action: ZoneLifecycleRecoveryAction.CancelPrepared, receipt: new(Other, "CancelPrepared", 0, Id)));
        Add("recovered-drain", Record(source, ZoneLifecycleAuthorityPhase.Active,
            action: ZoneLifecycleRecoveryAction.RecoveredActiveForDrain));
        Add("recovered-close", Record(source, ZoneLifecycleAuthorityPhase.DrainIntent, ZoneLifecycleOperationIntent.Close,
            action: ZoneLifecycleRecoveryAction.RecoveryClose));
        Add("active-unopened", Record(source, ZoneLifecycleAuthorityPhase.Active));
        Add("destination-active", Record(dest, ZoneLifecycleAuthorityPhase.Active));
        Add("destination-active-open", Record(dest, ZoneLifecycleAuthorityPhase.Active, seal: ZoneLifecycleOutboxSealState.Open));
        Add("switch-drain-intent", Record(source, ZoneLifecycleAuthorityPhase.DrainIntent,
            ZoneLifecycleOperationIntent.Switch, signed: handoff));
        Add("cancel-intent", Record(source, ZoneLifecycleAuthorityPhase.LifecycleIntent,
            ZoneLifecycleOperationIntent.CancelPrepared, action: ZoneLifecycleRecoveryAction.CancelPrepared));
        Add("active-granted", Record(source, ZoneLifecycleAuthorityPhase.Active, seal: ZoneLifecycleOutboxSealState.Open,
            permitPhase: ZoneLifecyclePermitPhase.Granted));
        Add("active-release-intent", Record(source, ZoneLifecycleAuthorityPhase.Active, seal: ZoneLifecycleOutboxSealState.Open,
            permitPhase: ZoneLifecyclePermitPhase.ReleaseIntent));
        Add("active-released", Record(source, ZoneLifecycleAuthorityPhase.Active, seal: ZoneLifecycleOutboxSealState.Open,
            permitPhase: ZoneLifecyclePermitPhase.Released));
        Add("recovered-release-intent", Record(source, ZoneLifecycleAuthorityPhase.DrainIntent, ZoneLifecycleOperationIntent.Close,
            ZoneLifecycleOutboxSealState.Open, ZoneLifecyclePermitPhase.ReleaseIntent, action: ZoneLifecycleRecoveryAction.RecoveryClose));
        Add("active-issued", Record(source, ZoneLifecycleAuthorityPhase.Active, seal: ZoneLifecycleOutboxSealState.Open, issued: 1));
        Add("active-acknowledged", Record(source, ZoneLifecycleAuthorityPhase.Active, seal: ZoneLifecycleOutboxSealState.Open, issued: 1, ack: 1));
        Add("active-changed-lease", Record(source, ZoneLifecycleAuthorityPhase.Active, mode: ZoneLifecycleLeaseMode.Recovery));
        var released = records["active-released"];
        var regrant = new ZoneLifecycleGatherPermit(source, Other, long.MaxValue, 4, "Gather", UpperHash, 1);
        Add("active-new-grant", new(1, released.Role, released.Phase, ZoneLifecyclePermitPhase.GrantIntent,
            released.OperationIntent, released.RecoveryAction, source, released.OriginalLease, released.Outbox, released.Correlations,
            latestPermit: regrant));

        CutAll("ready", ready);
        CutAll("switch-with-all-optionals", switched);
        Reject("oversize", new byte[maximum + 1]);
        Reject("trailing", ready.Concat(new byte[1]).ToArray());
        Change("version", ready, 3, 2);
        Change("generation", ready, 4, new byte[8]);
        Change("role", ready, 12, 0);
        Change("phase", ready, 13, 12);
        Change("permit-phase", ready, 14, 2);
        Change("intent", ready, 15, 4);
        Change("recovery-action", ready, 16, 4);
        Change("protocol", ready, 20, 3);
        Change("text-oversize", ready, 21, 0, 0, 0, 129);
        Change("text-empty", ready, 21, 0, 0, 0, 0);
        Change("text-invalid-utf8", ready, 25, 0xff);
        Change("text-surrogate", ready, 25, 0xed, 0xa0, 0x80);
        Change("text-whitespace", ready, 25, Encoding.UTF8.GetBytes("       "));
        Change("guid-nil", ready, 40, new byte[16]);
        Change("role-and-invalid-utf8", ready, 12, new byte[] { 99 }.Concat(ready[13..25]).Concat(new byte[] { 0xff }).ToArray());
        Change("lease-mode", ready, ready.Length - 8 - 25 - ZoneLifecycleAuthorityCodec.EncodeIdentity(source.PlacementIdentity()).Length - 9, 0);
        Change("lease-token", ready, ready.Length - 8 - 25 - ZoneLifecycleAuthorityCodec.EncodeIdentity(source.PlacementIdentity()).Length - 8, new byte[8]);
        Change("seal-state", ready, ready.Length - 8 - 25, 4);
        Change("correlation-presence", ready, ready.Length - 8, 2);
        Change("receipt-presence", ready, ready.Length - 3, 2);
        Change("permit-presence", ready, ready.Length - 2, 2);
        Change("handoff-presence", ready, ready.Length - 1, 2);
        Change("permit-frozen-max", active, active.Length - 5, 0, 0, 128, 1);
        Change("permit-operation", active, active.Length - 38, 2);
        int handoffOffset = switched.AsSpan().IndexOf(handoff.CanonicalBytes);
        Change("handoff-oversize", switched, handoffOffset - 4, 0, 0, 48, 1);
        Change("handoff-invalid-domain", switched, handoffOffset + 4, (byte)'Z');
        var transitions = new List<object>();
        ZoneLifecycleAuthorityRecord WithGeneration(string key, long generation)
        {
            var r = records[key];
            return new(generation, r.Role, r.Phase, r.PermitPhase, r.OperationIntent, r.RecoveryAction,
                r.OriginalC2, r.OriginalLease, r.Outbox, r.Correlations, r.Receipt, r.LatestPermit, r.Handoff);
        }
        void Transition(string from, string to, long fromGeneration, long toGeneration)
        {
            var previous = WithGeneration(from, fromGeneration);
            var current = WithGeneration(to, toGeneration);
            transitions.Add(new { From = from, To = to, FromGeneration = fromGeneration, ToGeneration = toGeneration,
                Ok = ZoneLifecycleAuthorityValidator.IsLegalDescendant(previous, current) });
        }
        foreach (string previous in records.Keys)
            foreach (string current in records.Keys)
                Transition(previous, current, 1, 2);
        Transition("ready", "commit", 2, 2);
        Transition("ready", "commit", 2, 1);
        Transition("ready", "commit", 1, long.MaxValue);
        Transition("ready", "commit", long.MaxValue - 1, long.MaxValue);
        Transition("commit", "commit", 1, long.MaxValue);
        var proofs = new List<object>();
        void Proof(string name, string? from, long previousGeneration, string to, long currentGeneration, string defect = "")
        {
            var previous = from == null ? null : WithGeneration(from, previousGeneration);
            var current = WithGeneration(to, currentGeneration);
            byte[]? previousBytes = previous == null ? null : ZoneLifecycleAuthorityCodec.Encode(previous);
            byte[] currentBytes = ZoneLifecycleAuthorityCodec.Encode(current);
            if (defect == "PreviousBytes") previousBytes = ready;
            if (defect == "CurrentBytes") currentBytes = ready;
            byte[]? previousHash = previousBytes == null ? null : SHA256.HashData(previousBytes);
            byte[] currentHash = SHA256.HashData(currentBytes);
            if (defect == "PreviousHash") previousHash![0] ^= 0xff;
            if (defect == "CurrentHash") currentHash[0] ^= 0xff;
            if (defect == "MissingPrevious") previousBytes = previousHash = null;
            bool ok = true;
            try { _ = new ZoneLifecycleAuthorityCheckpointProof(current, currentBytes, currentHash, previous, previousBytes, previousHash); }
            catch (ArgumentException) { ok = false; }
            proofs.Add(new { Name = name, From = from, To = to, FromGeneration = previousGeneration, ToGeneration = currentGeneration, Ok = ok,
                Previous = previousBytes == null ? null : Convert.ToHexString(previousBytes),
                PreviousHash = previousHash == null ? null : Convert.ToHexString(previousHash),
                Current = Convert.ToHexString(currentBytes), CurrentHash = Convert.ToHexString(currentHash) });
        }
        Proof("initial", null, 0, "ready", 1);
        Proof("exact-predecessor", "ready", 1, "commit", 2);
        Proof("skipped-generation", "ready", 1, "commit", long.MaxValue);
        Proof("equal-generation", "ready", 2, "commit", 2);
        Proof("wrong-predecessor-state", "commit", 1, "ready", 2);
        Proof("missing-predecessor-proof", "ready", 1, "commit", 2, "MissingPrevious");
        Proof("orphan-predecessor-proof", null, 0, "ready", 1, "PreviousBytes");
        Proof("wrong-predecessor-bytes", "ready", 2, "commit", 3, "PreviousBytes");
        Proof("wrong-predecessor-hash", "ready", 1, "commit", 2, "PreviousHash");
        Proof("wrong-current-bytes", "ready", 1, "commit", 2, "CurrentBytes");
        Proof("wrong-current-hash", "ready", 1, "commit", 2, "CurrentHash");
        return new { Maximum = maximum, Valid = valid, Invalid = invalid, Truncations = truncations,
            Transitions = transitions, Proofs = proofs };
    }
}
