namespace GatewayServer;

/// <summary>
/// Production <see cref="IGatewayLifecycleRecoveryAuthoritySource"/> backed by the host's frozen Zone
/// registrations and the Redis session-ownership store. Every answer is re-derived from live host state at
/// call time; nothing here caches a registration, lease or routing owner as a trusted boolean.
/// </summary>
internal sealed class GatewayLifecycleRecoveryHostAuthoritySource : IGatewayLifecycleRecoveryAuthoritySource
{
    /// <summary>Resolves the current frozen registration for a peer, or null when none is current.</summary>
    internal delegate ZoneConnection? RegistrationResolver(object peer);

    private readonly RegistrationResolver _resolve;
    private readonly ISessionOwnershipStore _owners;
    private readonly string _gatewayId;
    private readonly TimeSpan _leaseDuration;
    private readonly Func<DateTime> _utcNow;

    internal GatewayLifecycleRecoveryHostAuthoritySource(RegistrationResolver resolve, ISessionOwnershipStore owners,
        string gatewayId, TimeSpan leaseDuration, Func<DateTime>? utcNow = null)
    {
        _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        _owners = owners ?? throw new ArgumentNullException(nameof(owners));
        if (string.IsNullOrWhiteSpace(gatewayId)) throw new ArgumentException("Gateway identity is required.", nameof(gatewayId));
        if (leaseDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        _gatewayId = gatewayId;
        _leaseDuration = leaseDuration;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public bool TryCaptureCurrentRegistration(object peer, out GatewayLifecycleRecoveryZoneRegistration registration)
    {
        registration = null!;
        ZoneConnection? zone = _resolve(peer);
        if (zone is null || !ReferenceEquals(zone.Peer, peer)) return false;
        registration = new GatewayLifecycleRecoveryZoneRegistration(peer, zone.ZoneId, zone.ZoneManagerId, zone.ZoneName,
            zone.ZoneGeneration, zone.RegistrationReference.ToString("D"), zone.ConnectionAttempt, zone.HostGeneration);
        return true;
    }

    public bool IsCurrentRegistration(GatewayLifecycleRecoveryZoneRegistration registration)
    {
        if (registration is null) return false;
        ZoneConnection? zone = _resolve(registration.Peer);
        return zone is not null && ReferenceEquals(zone.Peer, registration.Peer) && zone.ZoneId == registration.NumericZoneId &&
            zone.ZoneManagerId == registration.ZoneId && zone.ZoneName == registration.ZoneName &&
            zone.ZoneGeneration == registration.ZoneGeneration &&
            zone.RegistrationReference.ToString("D") == registration.RegistrationReference &&
            zone.ConnectionAttempt == registration.ConnectionAttempt && zone.HostGeneration == registration.GatewayHostGeneration;
    }

    /// <summary>
    /// Synchronous shape/expiry gate only. The authoritative ZoneManager check runs through the asynchronous
    /// lease validator before and after every Progress operation.
    /// </summary>
    public bool IsCurrentRecoveryLease(GatewayLifecycleRecoveryLease lease) =>
        lease is not null && lease.Mode == "Recovery" && lease.FencingToken > 0 &&
        !string.IsNullOrWhiteSpace(lease.HolderId) && !string.IsNullOrWhiteSpace(lease.RequestId) &&
        !string.IsNullOrWhiteSpace(lease.ZoneId) && !string.IsNullOrWhiteSpace(lease.UserId) &&
        !string.IsNullOrWhiteSpace(lease.PlacementId) && lease.RuntimeGeneration > 0 &&
        lease.ExpiresUnixMilliseconds > new DateTimeOffset(_utcNow()).ToUnixTimeMilliseconds();

    /// <summary>
    /// Recovery routing ownership is keyed by the original consumer's auth session so a cold placement whose
    /// client session no longer exists still has exactly one fenced routing owner.
    /// </summary>
    public bool TryAcquireRoutingOwner(string authSessionId, int numericZoneId, out GatewayLifecycleRecoveryRoutingOwner owner)
    {
        owner = null!;
        if (string.IsNullOrWhiteSpace(authSessionId) || numericZoneId is < 1 or > 255) return false;
        try
        {
            // The store mints a new fence on every acquisition, even for the owner itself. A live ownership this
            // Gateway already holds is renewed instead, so the fence stays stable across the packets of one attempt;
            // only a missing, expired or foreign-but-expired ownership is acquired anew.
            DateTime now = _utcNow();
            SessionOwnershipLookup existing = _owners.Lookup(authSessionId, _gatewayId, now);
            if (existing.Status == SessionOwnershipStatus.OwnedBySelf && existing.Ownership.FencingToken > 0 &&
                _owners.TryRenewPreservingZone(authSessionId, _gatewayId, existing.Ownership.FencingToken, now, _leaseDuration,
                    out SessionOwnership renewed) && renewed.GatewayId == _gatewayId && renewed.FencingToken == existing.Ownership.FencingToken)
            {
                owner = new GatewayLifecycleRecoveryRoutingOwner(_gatewayId, renewed.FencingToken);
                return true;
            }
            if (!_owners.TryAcquire(authSessionId, _gatewayId, numericZoneId, now, _leaseDuration, out SessionOwnership ownership) ||
                ownership.GatewayId != _gatewayId || ownership.FencingToken <= 0) return false;
            owner = new GatewayLifecycleRecoveryRoutingOwner(_gatewayId, ownership.FencingToken);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Renews the exact live ownership without touching its stored routing Zone; a replaced or expired owner cannot be revived.</summary>
    public bool IsCurrentRoutingOwner(string authSessionId, GatewayLifecycleRecoveryRoutingOwner owner)
    {
        if (owner is null || string.IsNullOrWhiteSpace(authSessionId) || owner.GatewayInstanceId != _gatewayId || owner.FencingToken <= 0)
            return false;
        try
        {
            return _owners.TryRenewPreservingZone(authSessionId, _gatewayId, owner.FencingToken, _utcNow(), _leaseDuration,
                out SessionOwnership renewed) && renewed.GatewayId == _gatewayId && renewed.FencingToken == owner.FencingToken;
        }
        catch { return false; }
    }
}
