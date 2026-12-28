using System.Diagnostics;
using Npgsql;
using Seamless.Progress;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ProgressRuntimeSettingsTests
{
    [Theory]
    [InlineData("Canonical", null, "Canonical", false)]
    [InlineData("IsolatedProof", null, "IsolatedProof", false)]
    [InlineData("IsolatedProof", "false", "IsolatedProof", false)]
    [InlineData("IsolatedProof", "true", "IsolatedProof", true)]
    public void TryParse_AcceptsOnlyDeclaredModeAndRewardProofCombinations(
        string mode,
        string? rewardProof,
        string expectedMode,
        bool expectedRewardProof)
    {
        bool parsed = ProgressRuntimeSettings.TryParse(mode, rewardProof, out ProgressRuntimeMode runtimeMode, out bool enableRewardProof);

        Assert.True(parsed);
        Assert.Equal(expectedMode, runtimeMode.ToString());
        Assert.Equal(expectedRewardProof, enableRewardProof);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Proof")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData(" Canonical")]
    [InlineData("Canonical ")]
    [InlineData(" IsolatedProof")]
    [InlineData("IsolatedProof ")]
    [InlineData("canonical")]
    [InlineData("isolatedproof")]
    public void TryParse_RejectsMissingAndNonExactModes(string? mode)
    {
        Assert.False(ProgressRuntimeSettings.TryParse(mode, null, out _, out _));
    }

    [Theory]
    [InlineData("Canonical", "false")]
    [InlineData("Canonical", "true")]
    [InlineData("IsolatedProof", "")]
    [InlineData("IsolatedProof", "True")]
    [InlineData("IsolatedProof", "FALSE")]
    [InlineData("IsolatedProof", " false")]
    [InlineData("IsolatedProof", "true ")]
    [InlineData("IsolatedProof", "1")]
    public void TryParse_RejectsUndeclaredOrCanonicalRewardProofFlags(string mode, string rewardProof)
    {
        Assert.False(ProgressRuntimeSettings.TryParse(mode, rewardProof, out _, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("1")]
    [InlineData("canonical")]
    [InlineData("Canonical ")]
    public async Task InvalidRuntimeMode_ProcessExitsWithFixedDiagnostic(string? mode)
    {
        (int exitCode, string output) = await RunServerAsync(mode);

        Assert.Equal(78, exitCode);
        Assert.Equal("ProgressRuntimeModeInvalid", output);
    }

    [Theory]
    [InlineData("42P01")]
    [InlineData("42703")]
    [InlineData("42804")]
    [InlineData("23502")]
    [InlineData("23503")]
    [InlineData("23514")]
    public async Task ObserveDatabaseFailure_LatchesInvariantSchemaErrors(string sqlState)
    {
        await using var database = CreateDatabase();

        database.ObserveDatabaseFailure(new PostgresException("schema mismatch", "ERROR", "ERROR", sqlState));
        database.ObserveDatabaseFailure(new NpgsqlException("Connection refused."));

        Assert.True(database.HasSchemaFailure);
    }

    [Fact]
    public async Task ObserveDatabaseFailure_DoesNotLatchConnectionFailure()
    {
        await using var database = CreateDatabase();

        database.ObserveDatabaseFailure(new NpgsqlException("Connection refused."));

        Assert.False(database.HasSchemaFailure);
    }

    private static async Task<(int ExitCode, string Output)> RunServerAsync(string? mode)
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../ProgressServer/bin", configuration, "net10.0/ProgressServer.dll"));
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(dll);
        start.Environment.Remove("PROGRESS_RUNTIME_MODE");
        start.Environment.Remove("PROGRESS_ISOLATED_REWARD_PROOF_MODE");
        if (mode is not null) start.Environment["PROGRESS_RUNTIME_MODE"] = mode;

        using Process process = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
        Task<string> stderr = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            return (process.ExitCode, ((await stdout) + (await stderr)).Trim());
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static ProgressDatabase CreateDatabase() =>
        new("Host=localhost;Database=unused;Username=unused");
}
