using System.Diagnostics;

namespace GatewayServer;

internal static class RecoveryPolicy
{
    internal static string? SelectPreferredZoneName(string recoveryZoneName, int retryCount)
        => retryCount == 0 && !string.IsNullOrWhiteSpace(recoveryZoneName)
            ? recoveryZoneName
            : null;

    internal static bool HasExceededDeadline(
        long recoveryStartTimestamp,
        long currentTimestamp,
        TimeSpan maximumDuration)
    {
        if (recoveryStartTimestamp <= 0 || currentTimestamp < recoveryStartTimestamp)
            return false;

        double elapsedSeconds = (currentTimestamp - recoveryStartTimestamp) / (double)Stopwatch.Frequency;
        return elapsedSeconds >= maximumDuration.TotalSeconds;
    }
}
