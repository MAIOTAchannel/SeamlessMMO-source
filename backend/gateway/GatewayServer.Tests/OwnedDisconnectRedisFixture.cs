using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace GatewayServer.Tests;

/// <summary>One ephemeral, loopback-only Redis. No shared fixture, reaper, volume or existing-container mutation.</summary>
internal sealed class OwnedDisconnectRedisFixture : IAsyncDisposable
{
    private readonly string _owner = Guid.NewGuid().ToString("N");
    private readonly string _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private readonly IContainer _container;
    private readonly string _name;
    private bool _started;
    internal string ConnectionString => $"127.0.0.1:{_container.GetMappedPublicPort(6379)},password={_password}";

    internal OwnedDisconnectRedisFixture()
    {
        _name = "seamless-stage6-disconnect-test-" + _owner;
        _container = new ContainerBuilder("redis:7.4-alpine")
            .WithName(_name).WithLabel("seamless.stage6.test-owner", _owner)
            .WithCleanUp(false)
            .WithPortBinding(6379, true).WithTmpfsMount("/data")
            .WithCommand("redis-server", "--save", "", "--appendonly", "no", "--requirepass", _password)
            .WithCreateParameterModifier(p =>
            {
                foreach (var binding in p.HostConfig.PortBindings["6379/tcp"]) binding.HostIP = "127.0.0.1";
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Ready to accept connections"))
            .Build();
    }

    internal async Task StartAsync()
    {
        await _container.StartAsync();
        _started = true;
        await AssertOwned();
    }

    private async Task AssertOwned()
    {
        var start = new ProcessStartInfo("docker") { UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true };
        foreach (string arg in new[] { "inspect", "--format",
            "{\"id\":{{json .Id}},\"name\":{{json .Name}},\"labels\":{{json .Config.Labels}},\"ports\":{{json .HostConfig.PortBindings}},\"mounts\":{{json .Mounts}}}", _container.Id })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(deadline.Token);
        string json = await output; await error;
        if (process.ExitCode != 0) throw new InvalidOperationException("Owned test container inspection failed.");
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.GetProperty("id").GetString()!=_container.Id || root.GetProperty("name").GetString()!="/"+_name ||
            root.GetProperty("labels").GetProperty("seamless.stage6.test-owner").GetString()!=_owner ||
            root.GetProperty("ports").GetProperty("6379/tcp").EnumerateArray().Any(x=>x.GetProperty("HostIp").GetString()!="127.0.0.1") ||
            root.GetProperty("mounts").EnumerateArray().Any(x=>x.GetProperty("Type").GetString()!="tmpfs"))
            throw new InvalidOperationException("Owned test container identity differs.");
    }

    public async ValueTask DisposeAsync()
    {
        if (!_started) return;
        await AssertOwned(); // Refuse any cleanup on an unknown/replaced resource.
        await _container.StopAsync();
        await AssertOwned();
        var start = new ProcessStartInfo("docker") { UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true };
        start.ArgumentList.Add("rm"); start.ArgumentList.Add(_container.Id); // Already stopped and re-inspected; deliberately no --force.
        using var remove = Process.Start(start)!;
        Task<string> output=remove.StandardOutput.ReadToEndAsync(),error=remove.StandardError.ReadToEndAsync();
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await remove.WaitForExitAsync(deadline.Token); await output; await error;
        if(remove.ExitCode!=0) throw new InvalidOperationException("Owned test container removal failed.");
        await _container.DisposeAsync();
    }
}
