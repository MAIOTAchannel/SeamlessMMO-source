using System.Net;
using Testcontainers.PostgreSql;

namespace Seamless.E2ETests;

public sealed class ProgressCatalogPathE2ETests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly string _workingDirectory = Path.Combine(
        Path.GetTempPath(), $"seamless-progress-cwd-{Guid.NewGuid():N}");
    private ServerProcess? _progress;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_workingDirectory);
        await _postgres.StartAsync();
    }

    [Fact]
    public async Task DefaultRewardCatalogLoadsBesideExecutableFromUnrelatedWorkingDirectory()
    {
        int port = TestPaths.FreeTcpPort();
        string secret = "catalog-test-" + Guid.NewGuid().ToString("N");
        _progress = ServerProcess.Start(
            "progress-catalog-path",
            "ProgressServerDll",
            new Dictionary<string, string>
            {
                ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}",
                // The default metrics port 9185 can already be taken on a shared CI host.
                ["PROGRESS_METRICS_PORT"] = TestPaths.FreeTcpPort().ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["PROGRESS_SERVICE_SECRET"] = secret,
                ["PROGRESS_RUNTIME_MODE"] = "IsolatedProof",
                ["PROGRESS_ISOLATED_REWARD_PROOF_MODE"] = "false",
                ["PROGRESS_POSTGRES_CONNECTION_STRING"] = _postgres.GetConnectionString(),
            },
            _workingDirectory);
        _progress.WaitForTcpPort(port, TimeSpan.FromSeconds(20));

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        http.DefaultRequestHeaders.Add("X-Progress-Secret", secret);
        using HttpResponseMessage response = await http.GetAsync($"http://127.0.0.1:{port}/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(File.Exists(Path.Combine(_workingDirectory, "reward-catalog.json")));
    }

    public async Task DisposeAsync()
    {
        _progress?.Dispose();
        await _postgres.DisposeAsync();
        try
        {
            if (Directory.Exists(_workingDirectory)) Directory.Delete(_workingDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
