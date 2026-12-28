using Seamless.ZoneTransfer;

namespace GatewayServer;

/// <summary>
/// Gateway-side source closure for Step 7A. It has no Switch behavior: callers may obtain a
/// signed artifact only after the actual pending execution has reached a normal terminal state.
/// </summary>
internal sealed class GatewayTransferSkillHandoffCoordinator
{
    private sealed class SourceDrain
    {
        public required string HandoffId;
        public required string TransferId;
        public required ZoneTransferAdmissionTuple Source;
        public required ZoneTransferAdmissionTuple Destination;
    }

    private readonly SkillExecutionCoordinator _executions;
    private readonly SkillService _skills;
    private readonly TransferSkillCatalogSnapshot _catalog;
    private readonly byte[] _key;
    private readonly int _maximumOutstanding;
    private readonly Dictionary<string, SourceDrain> _drainsBySession = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ZoneTransferSkillHandoffPayload> _frozenByHandoffId = new(StringComparer.Ordinal);

    public GatewayTransferSkillHandoffCoordinator(SkillExecutionCoordinator executions, SkillService skills, SkillCatalog catalog, byte[] key, int maximumOutstanding = 32)
    {
        if (executions == null) throw new ArgumentNullException(nameof(executions));
        if (skills == null) throw new ArgumentNullException(nameof(skills));
        if (catalog == null) throw new ArgumentNullException(nameof(catalog));
        if (key == null || key.Length != 32 || maximumOutstanding <= 0) throw new ArgumentOutOfRangeException(nameof(key));
        _executions = executions; _skills = skills; _catalog = Snapshot(catalog); _key = (byte[])key.Clone(); _maximumOutstanding = maximumOutstanding;
    }

    public bool TryReserve(ZoneTransferAdmissionTuple source, ZoneTransferAdmissionTuple destination, string transferId, out string handoffId, out string reason)
    {
        handoffId=string.Empty;
        if(!ValidRequest(source,destination,transferId,out reason))return false;
        if(_drainsBySession.TryGetValue(source.SessionId,out SourceDrain? current))
        {if(current.TransferId!=transferId||!current.Source.Equals(source)||!current.Destination.Equals(destination)){reason="ConflictingDrain";return false;}handoffId=current.HandoffId;return true;}
        if(_drainsBySession.Count>=_maximumOutstanding){reason="HandoffCapacity";return false;}
        var drain=new SourceDrain{HandoffId=Guid.NewGuid().ToString("D"),TransferId=transferId,Source=source.Copy(),Destination=destination.Copy()};_drainsBySession.Add(source.SessionId,drain);handoffId=drain.HandoffId;return true;
    }

    public bool TryDrainAndFreeze(ZoneTransferAdmissionTuple source, ZoneTransferAdmissionTuple destination, string transferId, DateTime nowUtc, out ZoneTransferSkillHandoffPayload? payload, out string mac, out string reason)
    {
        payload = null; mac = string.Empty; reason = string.Empty;
        if (!ValidRequest(source, destination, transferId, out reason)) return false;
        if (!TryReserve(source,destination,transferId,out _,out reason) || !_drainsBySession.TryGetValue(source.SessionId, out SourceDrain? drain)) return false;
        if (!string.Equals(drain.TransferId, transferId, StringComparison.Ordinal) || !drain.Source.Equals(source) || !drain.Destination.Equals(destination)) { reason = "ConflictingDrain"; return false; }
        if (!_executions.TryBeginTransferDrain(source.SessionId, nowUtc, out bool complete)) { reason = "DrainRejected"; return false; }
        if (!complete) { reason = "Draining"; return false; }
        if (_frozenByHandoffId.TryGetValue(drain.HandoffId, out ZoneTransferSkillHandoffPayload? frozen))
        {
            payload = frozen.Copy(); mac = ZoneTransferHandoffSecret.Sign(frozen, _key); return true;
        }
        if (_frozenByHandoffId.Count >= _maximumOutstanding) { reason = "HandoffCapacity"; return false; }
        var candidate = new ZoneTransferSkillHandoffPayload(drain.HandoffId, transferId, drain.Source, drain.Destination, _skills.ExportCooldownsForTransfer(drain.Source.UserId, nowUtc));
        if (!candidate.IsValid(_catalog, out reason)) return false;
        if (candidate.EncodeBase64().Length > ZoneTransferSkillHandoffPayload.MaximumEncodedLength) { reason = "PayloadTooLarge"; return false; }
        _frozenByHandoffId.Add(candidate.HandoffId, candidate.Copy());
        payload = candidate.Copy(); mac = ZoneTransferHandoffSecret.Sign(candidate, _key); return true;
    }

    /// <summary>Step 7B will call this only for its exact abort; unrelated drains stay retained.</summary>
    public bool TryAbort(string transferId, ZoneTransferAdmissionTuple source)
    {
        if (source == null || !_drainsBySession.TryGetValue(source.SessionId, out SourceDrain? drain) || !string.Equals(drain.TransferId, transferId, StringComparison.Ordinal) || !drain.Source.Equals(source)) return false;
        _frozenByHandoffId.Remove(drain.HandoffId); _drainsBySession.Remove(source.SessionId); _executions.AbortTransferDrain(source.SessionId); return true;
    }

    public bool TryComplete(string transferId, ZoneTransferAdmissionTuple source)
    {
        if (source == null || !_drainsBySession.TryGetValue(source.SessionId, out SourceDrain? drain) ||
            !string.Equals(drain.TransferId, transferId, StringComparison.Ordinal) || !drain.Source.Equals(source) ||
            !_frozenByHandoffId.Remove(drain.HandoffId)) return false;
        _drainsBySession.Remove(source.SessionId);
        _executions.AbortTransferDrain(source.SessionId);
        return true;
    }

    public bool CanComplete(string transferId, ZoneTransferAdmissionTuple source)
    {
        return source is not null && _drainsBySession.TryGetValue(source.SessionId, out SourceDrain? drain) &&
            drain.TransferId == transferId && drain.Source.Equals(source) && _frozenByHandoffId.ContainsKey(drain.HandoffId);
    }

    private static bool ValidRequest(ZoneTransferAdmissionTuple source, ZoneTransferAdmissionTuple destination, string transferId, out string reason)
    {
        if (!ZoneTransferSkillHandoffPayload.ValidTuple(source) || !ZoneTransferSkillHandoffPayload.ValidTuple(destination) || !ZoneTransferSkillHandoffPayload.CanonicalGuid(transferId))
        { reason = "InvalidTuple"; return false; }
        var binding = new ZoneTransferSkillHandoffPayload("00000000-0000-0000-0000-000000000001", transferId, source, destination, Array.Empty<ZoneTransferSkillCooldown>());
        if (!binding.IsValid(out reason)) return false;
        return true;
    }

    private static TransferSkillCatalogSnapshot Snapshot(SkillCatalog catalog)
    {
        IEnumerable<TransferSkillCatalogEntry> entries = catalog.Skills.Select(definition =>
        {
            long maximum = (long)Math.Ceiling(definition.CooldownSeconds * 1000d);
            maximum = Math.Clamp(maximum, 0, ZoneTransferSkillHandoffPayload.MaximumCooldownMilliseconds);
            return new TransferSkillCatalogEntry(definition.Id, maximum);
        });
        return new TransferSkillCatalogSnapshot(entries);
    }
}
