namespace GatewayServer;

/// <summary>
/// Binds an untrusted Gather control packet's claimed zone tuple to the authenticated current
/// Zone registration that delivered it.  The peer lookup remains a host concern; keeping this
/// scalar comparison shared makes Grant and Receipt use the same full-zone rule.
/// </summary>
internal static class GatewayGatherPermitHostBinding
{
    internal static bool MatchesRegisteredZone(string registeredZoneId, string registeredZoneName, long registeredZoneGeneration,
        string packetZoneId, string packetZoneName, long packetZoneGeneration) =>
        string.Equals(registeredZoneId, packetZoneId, StringComparison.Ordinal) &&
        string.Equals(registeredZoneName, packetZoneName, StringComparison.Ordinal) &&
        registeredZoneGeneration == packetZoneGeneration;
}
