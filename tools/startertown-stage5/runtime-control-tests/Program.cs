using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Seamless.RuntimeOperations;

if (args.Length == 1 && args[0].StartsWith("--child-", StringComparison.Ordinal))
{
    if (args[0] == "--child-asp")
    {
        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.WebHost.UseSetting("urls", "http://127.0.0.1:0");
        await using var app = builder.Build();
        using var control = PrivateRuntimeControl.StartFromEnvironment(app.Lifetime.StopApplication);
        await app.RunAsync();
    }
    else
    {
        using var control = PrivateRuntimeControl.StartFromEnvironment(() => { });
        while (control?.StopRequested != true) await Task.Delay(5);
    }
    Console.WriteLine("NormalCleanupReached"); return 0;
}
var results = new List<object>();
try
{
    int callbacks = 0;
    void Check(string name, bool valid) { if (!valid) throw new InvalidOperationException(name); results.Add(new { name, passed = true }); }
    Check("absent-disabled", PrivateRuntimeControl.Start(_ => null, () => callbacks++) == null);
    foreach (var invalid in new Dictionary<string, string?>[]
    {
        new() { ["SEAMLESS_RUNTIME_CONTROL_PIPE"] = "partial" },
        new() { ["SEAMLESS_RUNTIME_CONTROL_PIPE"] = "../bad", ["SEAMLESS_RUNTIME_CONTROL_ID"] = "id", ["SEAMLESS_RUNTIME_CONTROL_TOKEN"] = new string('t', 64) },
        new() { ["SEAMLESS_RUNTIME_CONTROL_PIPE"] = "valid", ["SEAMLESS_RUNTIME_CONTROL_ID"] = "id", ["SEAMLESS_RUNTIME_CONTROL_TOKEN"] = "short" }
    })
    {
        bool refused = false;
        try { using var ignored = PrivateRuntimeControl.Start(k => invalid.GetValueOrDefault(k), () => callbacks++); }
        catch (InvalidOperationException) { refused = true; }
        Check("malformed-config-" + results.Count, refused);
    }
    string pipe = "seamless-test-" + Guid.NewGuid().ToString("N"), id = Guid.NewGuid().ToString("N"), token = new string('t', 64);
    var environment = new Dictionary<string, string?> { ["SEAMLESS_RUNTIME_CONTROL_PIPE"] = pipe, ["SEAMLESS_RUNTIME_CONTROL_ID"] = id, ["SEAMLESS_RUNTIME_CONTROL_TOKEN"] = token };
    using var process = Process.GetCurrentProcess();
    Dictionary<string, object> Request() => new() { ["protocolVersion"] = 1, ["command"] = "Stop", ["controlId"] = id, ["processId"] = process.Id, ["processStartUtc"] = process.StartTime.ToUniversalTime().ToString("O"), ["token"] = token };
    using (var server = PrivateRuntimeControl.Start(k => environment.GetValueOrDefault(k), () => Interlocked.Increment(ref callbacks)))
    {
        foreach ((string field, object value) in new (string, object)[] { ("protocolVersion", 2), ("command", "Kill"), ("controlId", "wrong"), ("processId", 1), ("processStartUtc", DateTime.UtcNow.AddDays(-1).ToString("O")), ("token", new string('x', 64)), ("protocolVersion", "1") })
        {
            var request = Request(); request[field] = value;
            Check("wrong-" + field + "-" + results.Count, !await Exchange(pipe, JsonSerializer.SerializeToUtf8Bytes(request)));
            Check("no-callback-" + results.Count, callbacks == 0 && server?.StopRequested == false);
        }
        Check("malformed-json", !await Exchange(pipe, Encoding.UTF8.GetBytes("{")));
        Check("oversized", !await Exchange(pipe, new byte[4097]));
        Check("partial-timeout", !await Exchange(pipe, Encoding.UTF8.GetBytes("{"), newline: false));
        Check("case-sensitive", !await Exchange(pipe, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Request()).Replace("protocolVersion", "ProtocolVersion"))));
        Check("rejections-no-callback", callbacks == 0);
        Check("authenticated-accepted", await Exchange(pipe, JsonSerializer.SerializeToUtf8Bytes(Request())));
        for (int i = 0; i < 100 && callbacks == 0; i++) await Task.Delay(5);
        Check("callback-once-stop-flag", callbacks == 1 && server?.StopRequested == true);
    }
    foreach (string mode in new[] { "asp", "loop" })
    {
        string childPipe = "seamless-child-" + Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(PrivateRuntimeControl).Assembly.Location); start.ArgumentList.Add("--child-" + mode);
        start.Environment["SEAMLESS_RUNTIME_CONTROL_PIPE"] = childPipe; start.Environment["SEAMLESS_RUNTIME_CONTROL_ID"] = id; start.Environment["SEAMLESS_RUNTIME_CONTROL_TOKEN"] = token;
        using var child = Process.Start(start)!;
        var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
        try
        {
            var request = Request(); request["processId"] = child.Id; request["processStartUtc"] = child.StartTime.ToUniversalTime().ToString("O");
            Check(mode + "-accepted", await Exchange(childPipe, JsonSerializer.SerializeToUtf8Bytes(request)));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10)); await child.WaitForExitAsync(deadline.Token);
            Check(mode + "-graceful-exit", child.ExitCode == 0 && (await stdout).Contains("NormalCleanupReached", StringComparison.Ordinal));
            _ = await stderr;
        }
        finally { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } }
    }
    Console.WriteLine(JsonSerializer.Serialize(new { passed = true, tests = results, databaseUsed = false })); return 0;
}
catch { Console.WriteLine(JsonSerializer.Serialize(new { passed = false, tests = results, databaseUsed = false })); return 1; }

static async Task<bool> Exchange(string name, byte[] bytes, bool newline = true)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    await client.ConnectAsync(deadline.Token); await client.WriteAsync(bytes, deadline.Token);
    if (newline) await client.WriteAsync(new byte[] { 10 }, deadline.Token);
    await client.FlushAsync(deadline.Token);
    try
    {
        using var reader = new StreamReader(client, Encoding.UTF8, false, 4096, leaveOpen: true);
        string? reply = await reader.ReadLineAsync(deadline.Token);
        if (reply == null) return false;
        using var json = JsonDocument.Parse(reply);
        return json.RootElement.GetProperty("accepted").GetBoolean() && !json.RootElement.GetProperty("saveConfirmed").GetBoolean() && !reply.Contains("token", StringComparison.OrdinalIgnoreCase);
    }
    catch (IOException) { return false; }
}
