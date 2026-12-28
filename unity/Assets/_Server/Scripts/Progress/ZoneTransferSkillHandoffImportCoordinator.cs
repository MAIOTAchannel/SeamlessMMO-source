using System;
using System.Diagnostics;
using Seamless.ZoneTransfer;

namespace Seamless.ZoneProgress
{
    /// <summary>Step 7A destination receiver. It records no gameplay state and cannot activate a placement.</summary>
    public sealed class ZoneTransferSkillHandoffImportCoordinator
    {
        private readonly byte[] _key;
        private readonly ZoneTransferSkillHandoffImportLedger _ledger;
        private readonly Func<long> _monotonicMilliseconds;
        private readonly TransferSkillCatalogSnapshot _catalog;
        public ZoneTransferSkillHandoffImportCoordinator(byte[] key, int maximumEntries, ITransferSkillCatalog catalog, Func<long> monotonicMilliseconds = null)
        {
            if (key == null || key.Length != 32 || maximumEntries <= 0 || catalog == null) throw new ArgumentException("A dedicated 32-byte key, catalog and bounded ledger are required.");
            _key = (byte[])key.Clone();
            _catalog = new TransferSkillCatalogSnapshot(catalog.Entries, Math.Max(1, catalog.MaximumTransferEntries), catalog.MaximumSkillIdUtf8Bytes);
            _ledger = new ZoneTransferSkillHandoffImportLedger(maximumEntries, _catalog);
            _monotonicMilliseconds = monotonicMilliseconds ?? (() => Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency);
        }
        public bool TryImport(ZoneTransferSkillHandoff2Packet packet, PreparedTransferAdmissionSnapshot prepared, out ZoneTransferSkillHandoffAck2Packet acknowledgement)
        {
            acknowledgement = null;
            if (!ZoneTransferSkillHandoffPacketValidation.IsValid(packet) || prepared == null || !ZoneTransferSkillHandoffPayload.TryDecodeBase64(packet.PayloadBase64, out ZoneTransferSkillHandoffPayload payload) || !payload.IsValid(_catalog, out _) || !ZoneTransferHandoffSecret.Verify(payload, packet.Mac, _key) || !prepared.IsCurrentExact(payload.Destination)) return false;
            string hash = payload.PayloadHash();
            if (!string.Equals(hash, packet.PayloadHash, StringComparison.Ordinal) || !_ledger.TryImport(payload, hash, payload.Destination.GatewayInstanceId, prepared.Destination, _monotonicMilliseconds(), out string ack)) return false;
            acknowledgement = new ZoneTransferSkillHandoffAck2Packet { HandoffId = payload.HandoffId, TransferId = payload.TransferId, PayloadBase64 = packet.PayloadBase64, PayloadHash = hash, Acknowledgement = ack };
            return true;
        }
        internal bool TryValidateForPreparedOpen(ZoneTransferSkillHandoff2Packet packet, ZoneTransferAdmissionTuple destination,
            out ZoneLifecycleSignedHandoff handoff)
        {
            handoff = null;
            if (!ZoneTransferSkillHandoffPacketValidation.IsValid(packet) || destination == null ||
                !ZoneTransferSkillHandoffPayload.TryDecodeBase64(packet.PayloadBase64, out ZoneTransferSkillHandoffPayload payload) ||
                !payload.IsValid(_catalog, out _) || !payload.Destination.Equals(destination) ||
                !string.Equals(payload.PayloadHash(), packet.PayloadHash, StringComparison.Ordinal) ||
                !ZoneTransferHandoffSecret.Verify(payload, packet.Mac, _key)) return false;
            try { handoff = ZoneLifecycleAuthorityAdapters.FromHandoff(packet, _key); return true; }
            catch (ArgumentException) { return false; }
        }
        public int Count => _ledger.Count;
        public bool TryGetForActivation(string handoffId,string payloadHash,ZoneTransferAdmissionTuple destination,out System.Collections.Generic.IReadOnlyList<ZoneTransferSkillCooldown> cooldowns,out long importedMonotonicMilliseconds)
            => _ledger.TryGetForActivation(handoffId,payloadHash,destination,_monotonicMilliseconds(),out cooldowns,out importedMonotonicMilliseconds);
        public bool TryAbort(string handoffId,string payloadHash,ZoneTransferAdmissionTuple destination)=>_ledger.TryAbort(handoffId,payloadHash,destination);
        public bool TryReleaseRetiredDestination(ZoneTransferAdmissionTuple destination) => _ledger.TryReleaseRetiredDestination(destination);
    }
}
