extern alias gatewayapp;
using StackExchange.Redis;
using Xunit;
using Maintenance = gatewayapp::GatewayServer.InviteSweepMaintenance;

public sealed class InviteSweepMaintenanceTests
{
    [Fact]
    public void TransientPartyFailureDoesNotBlockGuildAndRetriesOnNextScheduledSweep()
    {
        var now = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);
        var next = DateTime.MinValue; var warnings = new List<string>(); int partyCalls = 0, guildCalls = 0;
        void Party(DateTime _) { if (++partyCalls == 1) throw new RedisTimeoutException("fixture", (CommandStatus)0); }
        void Guild(DateTime _) => guildCalls++;
        void Warn(string scope, string code) => warnings.Add(scope + ":" + code);
        Maintenance.RunIfDue(ref next, now, TimeSpan.FromSeconds(5), Party, Guild, Warn);
        Assert.Equal(1, partyCalls); Assert.Equal(1, guildCalls); Assert.Equal(["party:RedisTimeoutException"], warnings);
        Maintenance.RunIfDue(ref next, now.AddSeconds(4), TimeSpan.FromSeconds(5), Party, Guild, Warn);
        Assert.Equal(1, partyCalls); Assert.Equal(1, guildCalls);
        Maintenance.RunIfDue(ref next, now.AddSeconds(5), TimeSpan.FromSeconds(5), Party, Guild, Warn);
        Assert.Equal(2, partyCalls); Assert.Equal(2, guildCalls); Assert.Single(warnings);
    }

    [Fact]
    public void TransientGuildConnectionFailureDoesNotAffectPartyAndRetriesLater()
    {
        var now = DateTime.UtcNow; var next = DateTime.MinValue; int party = 0, guild = 0; var warnings = new List<string>();
        void Guild(DateTime _) { if (++guild == 1) throw new RedisConnectionException(ConnectionFailureType.SocketFailure, "fixture"); }
        Maintenance.RunIfDue(ref next, now, TimeSpan.FromSeconds(5), _ => party++, Guild, (scope, code) => warnings.Add(scope + ":" + code));
        Maintenance.RunIfDue(ref next, now.AddSeconds(5), TimeSpan.FromSeconds(5), _ => party++, Guild, (scope, code) => warnings.Add(scope + ":" + code));
        Assert.Equal(2, party); Assert.Equal(2, guild); Assert.Equal(["guild:RedisConnectionException"], warnings);
    }

    [Fact]
    public void NonTransientErrorsPropagate()
    {
        var next = DateTime.MinValue;
        Assert.Throws<InvalidOperationException>(() => Maintenance.RunIfDue(ref next, DateTime.UtcNow, TimeSpan.FromSeconds(5),
            _ => throw new InvalidOperationException("bug"), _ => { }, (_, _) => { }));
    }

    [Theory]
    [InlineData(ConnectionFailureType.AuthenticationFailure)]
    [InlineData(ConnectionFailureType.ProtocolFailure)]
    [InlineData(ConnectionFailureType.InternalFailure)]
    public void NonTransientRedisFailuresPropagate(ConnectionFailureType failure)
    {
        var next = DateTime.MinValue;
        Assert.Throws<RedisConnectionException>(() => Maintenance.RunIfDue(ref next, DateTime.UtcNow, TimeSpan.FromSeconds(5),
            _ => throw new RedisConnectionException(failure, "fixture"), _ => { }, (_, _) => { }));
    }
    [Fact]
    public void TimeoutAfterPossibleWriteIsReportedIncompleteWithoutImmediateRetry()
    {
        var now = DateTime.UtcNow; var next = DateTime.MinValue; int calls = 0, possibleWrites = 0, guild = 0;
        var warnings = new List<string>();
        Maintenance.RunIfDue(ref next, now, TimeSpan.FromSeconds(5), _ =>
        {
            calls++; possibleWrites++; // The write outcome is deliberately unknown.
            throw new RedisTimeoutException("fixture", (CommandStatus)0);
        }, _ => guild++, (scope, code) => warnings.Add(scope + ":" + code));
        Assert.Equal(1, calls); Assert.Equal(1, possibleWrites); Assert.Equal(1, guild);
        Assert.Equal(["party:RedisTimeoutException"], warnings);
        Maintenance.RunIfDue(ref next, now.AddSeconds(4), TimeSpan.FromSeconds(5), _ => calls++, _ => guild++, (_, _) => { });
        Assert.Equal(1, calls); Assert.Equal(1, guild);
    }

}
