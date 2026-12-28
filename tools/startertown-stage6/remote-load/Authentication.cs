using Auth.V1;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;

namespace StarterTown.RemoteLoad;

internal sealed record LoginIdentity(string UserId, string Token);
internal sealed record AuthSample(string Operation, double Milliseconds, bool Success);
internal interface IAuthentication
{
    Task<LoginIdentity> Authenticate(string username, string password, bool register, Action<AuthSample> sample, CancellationToken stop);
}

internal enum AuthTransport { Native, GrpcWeb }

/// <summary>OS certificate validation remains the default. No token, account name, or server error is logged.</summary>
internal sealed class Authentication : IAuthentication, IDisposable
{
    internal static string CreateTestUsername(bool discovery) =>
        (discovery ? "sd" : "sl") + Convert.ToHexString(RandomNumberGenerator.GetBytes(15));
    private readonly GrpcChannel _channel;
    internal Authentication(Uri endpoint) : this(endpoint, ReadTransport(Environment.GetEnvironmentVariable("STAGE6_AUTH_TRANSPORT"))) { }
    internal Authentication(Uri endpoint, AuthTransport transport) => _channel = CreateChannel(endpoint, transport);
    internal static AuthTransport ReadTransport(string? value) => value switch
    {
        null or "" or "native" => AuthTransport.Native,
        "grpc-web" => AuthTransport.GrpcWeb,
        _ => throw new ToolFailure("InvalidAuthTransport")
    };
    private static GrpcChannel CreateChannel(Uri endpoint, AuthTransport transport) => transport switch
    {
        AuthTransport.Native => GrpcChannel.ForAddress(endpoint),
        AuthTransport.GrpcWeb => GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler()),
            HttpVersion = HttpVersion.Version11,
            HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            DisposeHttpClient = true
        }),
        _ => throw new ToolFailure("InvalidAuthTransport")
    };
    public async Task<LoginIdentity> Authenticate(string username, string password, bool register, Action<AuthSample> sample, CancellationToken stop)
    {
        var client = new AuthService.AuthServiceClient(_channel);
        async Task<T> Measure<T>(string operation, Func<Task<T>> call, Func<T, bool> success)
        {
            long started = Stopwatch.GetTimestamp();
            try { T result = await call(); sample(new(operation, Stopwatch.GetElapsedTime(started).TotalMilliseconds, success(result))); return result; }
            catch { sample(new(operation, Stopwatch.GetElapsedTime(started).TotalMilliseconds, false)); throw new ToolFailure("AuthRpcFailed"); }
        }
        if (register)
        {
            var reply = await Measure("Register", () => client.RegisterAsync(new RegisterRequest { Username = username, Password = password }, deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: stop).ResponseAsync, r => r.Success);
            if (!reply.Success) throw new ToolFailure("TestAccountRegistrationFailed");
        }
        var login = await Measure("Login", () => client.LoginAsync(new LoginRequest { Username = username, Password = password }, deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: stop).ResponseAsync, r => r.Success);
        if (!login.Success || login.UserId.Length == 0 || login.AuthToken.Length == 0) throw new ToolFailure("LoginFailed");
        return new(login.UserId, login.AuthToken);
    }
    public void Dispose() => _channel.Dispose();
}
