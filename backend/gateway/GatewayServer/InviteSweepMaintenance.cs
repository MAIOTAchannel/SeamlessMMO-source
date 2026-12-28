using StackExchange.Redis;

namespace GatewayServer;

/// <summary>Isolates transient Redis faults to one periodic invitation sweep.</summary>
internal static class InviteSweepMaintenance
{
    internal static void RunIfDue(ref DateTime nextUtc, DateTime nowUtc, TimeSpan interval,
        Action<DateTime> party, Action<DateTime> guild, Action<string, string> warn)
    {
        if (nowUtc < nextUtc) return;
        nextUtc = nowUtc + interval;
        RunOne("party", () => party(nowUtc), warn);
        RunOne("guild", () => guild(nowUtc), warn);
    }

    private static void RunOne(string name, Action sweep, Action<string, string> warn)
    {
        try { sweep(); }
        catch (RedisTimeoutException) { warn(name, "RedisTimeoutException"); }
        catch (RedisConnectionException error) when (error.FailureType is
            ConnectionFailureType.UnableToResolvePhysicalConnection or ConnectionFailureType.SocketFailure or
            ConnectionFailureType.SocketClosed or ConnectionFailureType.UnableToConnect or ConnectionFailureType.Loading)
        { warn(name, "RedisConnectionException"); }
    }
}
