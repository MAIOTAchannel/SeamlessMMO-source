#nullable enable
using Auth.V1;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Seamless.BotClient;
internal sealed class AuthenticationFailureException(string code) : Exception(code)
{
    public bool IsLoginUnavailable => Message == "LoginRpcUnavailable";
}

internal sealed class LoginBackoff
{
    double nextLogin;

    public bool CanStart(double now) => now >= nextLogin;

    public void ObserveUnavailable(double now, int loginFailures)
    {
        // A failure is shared across slots, and the authentication gate still stops at three.
        nextLogin = Math.Max(nextLogin, now + Math.Min(30, Math.Pow(2, Math.Min(loginFailures, 5))));
    }
}
internal sealed class Account
{
    public string Username { get; set; } = "";
    public string EncryptedPassword { get; set; } = "";
    public string State { get; set; } = "pending";
}

internal sealed class Authentication : IDisposable
{
    readonly GrpcChannel channel;
    readonly string path;
    readonly List<Account> accounts;
    readonly AuthGate gate;
    readonly RegistrationBudget registrationBudget;
    public Authentication(Profile profile, AuthGate gate, int maxRegistrations)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Account protection requires Windows DPAPI");
        this.gate = gate;
        registrationBudget = new RegistrationBudget(maxRegistrations);
        var handler = CreateHttpHandler();
        var options = CreateChannelOptions(profile.AuthTransport, handler);
        channel = GrpcChannel.ForAddress(profile.AuthUrl, options);
        string basePath = Environment.GetEnvironmentVariable("BOT_ACCOUNT_ROOT") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SeamlessBotClient");
        path = ValidateAccountPaths(basePath, Config.ProfileKey(profile));
        accounts = File.Exists(path) ? JsonSerializer.Deserialize<List<Account>>(File.ReadAllText(path), Config.Json) ?? [] : [];
    }

    internal static GrpcChannelOptions CreateChannelOptions(string transport, HttpClientHandler handler) => transport == "grpc-web" ? new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, handler),
            HttpVersion = HttpVersion.Version11,
            HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            DisposeHttpClient = true
        }

        : new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true };

    internal static HttpClientHandler CreateHttpHandler() => new() { AllowAutoRedirect = false };

    internal static string ValidateAccountRoot(string basePath)
    {
        if (!Path.IsPathFullyQualified(basePath))
            throw new ArgumentException("BOT_ACCOUNT_ROOT must be an absolute path");
        string full = Path.GetFullPath(basePath);
        var remaining = new Stack<string>();
        var parent = new DirectoryInfo(full);
        while (!parent.Exists && parent.Parent != null)
        {
            remaining.Push(parent.Name);
            parent = parent.Parent;
        }
        string resolved = (parent.Attributes & FileAttributes.ReparsePoint) != 0 ? parent.ResolveLinkTarget(true)?.FullName ?? parent.FullName : parent.FullName;
        foreach (string part in remaining)
            resolved = Path.Combine(resolved, part);
        for (DirectoryInfo? dir = new(resolved); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, ".git")) || Directory.Exists(Path.Combine(dir.FullName, ".git")))
                throw new ArgumentException("BOT_ACCOUNT_ROOT must be outside a git repository");
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0 && dir.ResolveLinkTarget(true) is DirectoryInfo target && target.FullName != dir.FullName)
                return ValidateAccountRoot(Path.Combine(target.FullName, Path.GetRelativePath(dir.FullName, resolved)));
        }
        return Path.GetFullPath(resolved);
    }

    internal static string ValidateAccountPaths(string basePath, string profileKey)
    {
        string root = ValidateAccountRoot(basePath);
        string directory = ValidateAccountRoot(Path.Combine(root, profileKey));
        string accountPath = Path.Combine(directory, "accounts.json");
        ValidateAccountFile(accountPath);
        ValidateAccountFile(accountPath + ".tmp");
        return accountPath;
    }

    private static void ValidateAccountFile(string filePath)
    {
        var file = new FileInfo(filePath);
        if (file.LinkTarget == null)
            return;
        var target = file.ResolveLinkTarget(true) ?? throw new IOException("Cannot resolve account file link");
        ValidateAccountRoot(Path.GetDirectoryName(target.FullName)!);
    }

    void Save()
    {
        ValidateAccountRoot(Path.GetDirectoryName(path)!);
        ValidateAccountFile(path);
        ValidateAccountFile(path + ".tmp");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        ValidateAccountRoot(Path.GetDirectoryName(path)!);
        ValidateAccountFile(path);
        ValidateAccountFile(path + ".tmp");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(accounts, Config.Json));
        File.Move(temp, path, true);
    }

    public async Task<(string UserId, string Token)> Login(int index, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Account protection requires Windows DPAPI");
        if (gate.Stopped)
            throw new InvalidOperationException("Authentication halted after three consecutive failures");
        Account CreateAccount()
        {
            var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            return new Account
            {
                Username = "bot_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant(),
                EncryptedPassword = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser)),
                State = "new"
            };
        }

        while (accounts.Count <= index)
        {
            accounts.Add(CreateAccount());
            Save();
        }

        var a = accounts[index];
        if (a.State == "pending")
        {
            a = CreateAccount();
            accounts[index] = a;
            Save();
        }

        string passwordValue = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(a.EncryptedPassword), null, DataProtectionScope.CurrentUser));
        var client = new AuthService.AuthServiceClient(channel);
        bool registrationStage = false;
        return await RunAuthentication(gate, async () =>
        {
            if (a.State == "new")
            {
                if (!registrationBudget.TryTake())
                    throw new InvalidOperationException("Registration limit reached");
                a.State = "pending";
                Save();
                registrationStage = true;
                var registration = await client.RegisterAsync(new RegisterRequest { Username = a.Username, Password = passwordValue }, deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: ct).ResponseAsync;
                if (!registration.Success)
                    throw new AuthenticationFailureException("RegistrationRejected");
                gate.RegistrationSucceeded();
                registrationStage = false;
                a.State = "registered";
                Save();
            }

            var login = await client.LoginAsync(new LoginRequest { Username = a.Username, Password = passwordValue }, deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: ct).ResponseAsync;
            if (!login.Success || login.UserId.Length == 0 || login.AuthToken.Length == 0)
                throw new AuthenticationFailureException("LoginRejected");
            return (login.UserId, login.AuthToken);
        }, ct, () => registrationStage);
    }

    internal static async Task<T> RunAuthentication<T>(AuthGate gate, Func<Task<T>> attempt, CancellationToken ct, Func<bool>? isRegistration = null)
    {
        try
        {
            T result = await attempt();
            gate.Observe(true);
            return result;
        }
        catch (OperationCanceledException)when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Grpc.Core.RpcException error) when (ct.IsCancellationRequested && error.StatusCode == Grpc.Core.StatusCode.Cancelled)
        {
            // Grpc.Net.Client は既定で、こちらからのキャンセルを RpcException(Cancelled) で返す。
            // 終了処理が打ち切った認証は失敗ではないので、失敗数に数えない。期限超過や拒否はここに入らない。
            throw new OperationCanceledException("Authentication canceled", error, ct);
        }
        catch (Grpc.Core.RpcException error)
        {
            bool registration = isRegistration?.Invoke() == true;
            gate.Observe(false, registration);
            throw new AuthenticationFailureException($"{(registration ? "Register" : "Login")}Rpc{error.StatusCode}");
        }
        catch (AuthenticationFailureException)
        {
            gate.Observe(false, isRegistration?.Invoke() == true);
            throw;
        }
    }

    public void Dispose() => channel.Dispose();
}

internal sealed class RegistrationBudget(int maximum)
{
    private int _used;
    public bool TryTake()
    {
        if (_used >= maximum)
            return false;
        _used++;
        return true;
    }
}
