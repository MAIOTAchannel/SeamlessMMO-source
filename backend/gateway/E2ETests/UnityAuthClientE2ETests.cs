using System.Net;

namespace Seamless.E2ETests;

/// <summary>
/// Unity の AuthClient を実 AuthServer に接続し、gRPC-Web の成功経路と
/// 自動登録経路を確認します。
/// </summary>
public sealed class UnityAuthClientE2ETests : IDisposable
{
    private const string Password = "correct-horse-battery";
    private readonly TestCluster _cluster = TestCluster.Start();

    public void Dispose() => _cluster.Dispose();

    [Fact]
    public async Task AuthClient_RegisterAndLoginSucceedAgainstAuthServer()
    {
        string username = "unity-auth-" + Guid.NewGuid().ToString("N").Substring(0, 12);

        AuthClient.LoginResult registration = await AuthClient.RegisterAsync(
            _cluster.AuthAddress, username, Password);
        Assert.True(registration.Success, registration.Error);
        Assert.NotEmpty(registration.UserId);
        Assert.NotEmpty(registration.AuthToken);

        AuthClient.LoginResult login = await AuthClient.LoginAsync(
            _cluster.AuthAddress, username, Password, autoRegister: false);
        Assert.True(login.Success, login.Error);
        Assert.Equal(registration.UserId, login.UserId);
        Assert.NotEmpty(login.AuthToken);
    }

    [Fact]
    public async Task AuthClient_AutoRegisterThenLoginSucceedsAgainstAuthServer()
    {
        string username = "unity-auto-auth-" + Guid.NewGuid().ToString("N").Substring(0, 10);

        AuthClient.LoginResult login = await AuthClient.LoginAsync(
            _cluster.AuthAddress, username, Password, autoRegister: true);

        Assert.True(login.Success, login.Error);
        Assert.NotEmpty(login.UserId);
        Assert.NotEmpty(login.AuthToken);
    }

    [Fact]
    public async Task AuthClient_TimeoutIsFiniteAndTheNextLoginCanRetry()
    {
        string username = "unity-timeout-" + Guid.NewGuid().ToString("N").Substring(0, 10);
        int port = TestPaths.FreeTcpPort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        Task<HttpListenerContext> pendingRequest = listener.GetContextAsync();

        AuthClient.LoginResult timedOut = await AuthClient.LoginAsync(
            $"http://127.0.0.1:{port}", username, Password, autoRegister: true);

        Assert.False(timedOut.Success);
        Assert.Contains("時間内", timedOut.Error, StringComparison.Ordinal);

        listener.Stop();

        AuthClient.LoginResult retry = await AuthClient.LoginAsync(
            _cluster.AuthAddress, username, Password, autoRegister: true);
        Assert.True(retry.Success, retry.Error);
        Assert.NotEmpty(retry.UserId);
        Assert.NotEmpty(retry.AuthToken);
        _ = pendingRequest;
    }

    [Fact]
    public async Task AuthClient_ReportsCallerCancellationSeparately()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        AuthClient.LoginResult result = await AuthClient.LoginAsync(
            _cluster.AuthAddress, "unity-canceled", Password, autoRegister: false,
            cancellationToken: cancellation.Token);

        Assert.False(result.Success);
        Assert.Equal("認証がキャンセルされました。", result.Error);
    }
}
