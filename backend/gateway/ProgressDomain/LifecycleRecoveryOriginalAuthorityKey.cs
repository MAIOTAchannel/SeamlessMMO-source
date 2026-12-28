using Seamless.ZoneProgress;

namespace Seamless.Progression;

/// <summary>Recreates the cleanup locator after process loss from the immutable Original C2.</summary>
internal static class LifecycleRecoveryOriginalAuthorityKey
{
    internal static string Compute(ZoneLifecycleFullC2 value) => ZoneLifecycleRecoveryOriginalAuthorityKey.Compute(value);
    internal static string ComputeSha256(ZoneLifecycleFullC2 value) => ZoneLifecycleRecoveryOriginalAuthorityKey.ComputeSha256(value);
}
