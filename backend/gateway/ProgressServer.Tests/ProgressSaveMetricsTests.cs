using Prometheus;
using Seamless.Progress;
using Seamless.Progression;
using Seamless.Trading;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ProgressSaveMetricsTests : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres;
    private readonly CollectorRegistry _registry = Metrics.NewCustomRegistry();
    private readonly ProgressSaveMetrics _metrics;
    private ProgressDatabase _database = null!;
    private UserCommandDispatcher _dispatcher = null!;
    private TradeService _trade = null!;

    public ProgressSaveMetricsTests(PostgresClusterFixture postgresCluster)
    {
        _postgres = postgresCluster.NewTestCluster();
        _metrics = new ProgressSaveMetrics(_registry);
    }

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof, _metrics);
        await _database.InitializeAsync(CancellationToken.None);
        _dispatcher = new UserCommandDispatcher();
        _trade = new TradeService(_database, _dispatcher);
    }

    public async Task DisposeAsync() { await _database.DisposeAsync(); await _postgres.DisposeAsync(); }

    [Fact]
    public async Task EveryOperationSeriesIsExportedAtZeroBeforeAnyFailure()
    {
        string exposition = await ScrapeAsync();
        foreach (string operation in ProgressSaveOperation.All)
            Assert.Contains($"{ProgressSaveMetrics.FailureMetricName}{{operation=\"{operation}\"}} 0", exposition, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KillRewardDatabaseFailureIncrementsTheCounterAndSuccessDoesNot()
    {
        var rewards = new KillRewardService(_database, _dispatcher, Catalog(), isolatedProofMode: true);
        SessionRegistrationResponse session = await _trade.RegisterSessionAsync(
            new SessionRegistrationRequest { UserId = "alice", SessionId = "gateway-a" }, CancellationToken.None);
        Assert.True((await rewards.ExecuteAsync(Request("alice", session.SessionEpoch), default)).Recorded);
        Assert.Equal(0, _metrics.FailureCount(ProgressSaveOperation.KillReward));

        await using (var connection = await _database.OpenConnectionAsync(CancellationToken.None))
        await using (var drop = new Npgsql.NpgsqlCommand("DROP TABLE trade_proof.reward_event_result CASCADE;", connection))
            await drop.ExecuteNonQueryAsync();

        Assert.Equal("Unavailable", (await rewards.ExecuteAsync(Request("alice", session.SessionEpoch), default)).Outcome);
        Assert.Equal(1, _metrics.FailureCount(ProgressSaveOperation.KillReward));
        string exposition = await ScrapeAsync();
        Assert.Contains($"{ProgressSaveMetrics.FailureMetricName}{{operation=\"kill_reward\"}} 1", exposition, StringComparison.Ordinal);
        Assert.Contains($"{ProgressSaveMetrics.FailureMetricName}{{operation=\"normal_command\"}} 0", exposition, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TradeReadFailureIsNotCountedButMutationFailureIs()
    {
        SessionRegistrationResponse session = await _trade.RegisterSessionAsync(
            new SessionRegistrationRequest { UserId = "alice", SessionId = "gateway-a" }, CancellationToken.None);
        await using (var connection = await _database.OpenConnectionAsync(CancellationToken.None))
        await using (var drop = new Npgsql.NpgsqlCommand("DROP TABLE trade_proof.progress_outbox CASCADE;", connection))
            await drop.ExecuteNonQueryAsync();

        TradeResponse read = await _trade.ExecuteAsync(new ProgressCommandRequest
        {
            UserId = "alice", SessionEpoch = session.SessionEpoch, Command = new TradeRequest { Operation = "ReadOutbox" },
        }, CancellationToken.None);
        Assert.Equal("Unavailable", read.Outcome);
        Assert.Equal(0, _metrics.FailureCount(ProgressSaveOperation.TradeCommand));

        await using (var connection = await _database.OpenConnectionAsync(CancellationToken.None))
        await using (var drop = new Npgsql.NpgsqlCommand("DROP TABLE trade_proof.command_epoch CASCADE;", connection))
            await drop.ExecuteNonQueryAsync();
        TradeResponse mutation = await _trade.ExecuteAsync(new ProgressCommandRequest
        {
            UserId = "alice", SessionEpoch = session.SessionEpoch,
            Command = new TradeRequest { Operation = "CreateTrade", CommandEpoch = 1, Sequence = 1, PeerUserId = "bob" },
        }, CancellationToken.None);
        Assert.Equal("Unavailable", mutation.Outcome);
        Assert.Equal(1, _metrics.FailureCount(ProgressSaveOperation.TradeCommand));
    }

    private async Task<string> ScrapeAsync()
    {
        await using var stream = new MemoryStream();
        await _registry.CollectAndExportAsTextAsync(stream, CancellationToken.None);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static KillRewardRequest Request(string user, long sessionEpoch) => new()
    {
        EventId = Guid.NewGuid().ToString(), UserId = user, SessionEpoch = sessionEpoch, EnemyId = "enemy01",
    };

    private static RewardCatalog Catalog() => RewardCatalog.From([
        new KillRewardDefinition { EnemyId = "enemy01", Experience = 10, DropItemId = "slime_jelly", DropDefinitionVersion = 1, DropMaxStack = 20 },
    ]);
}
