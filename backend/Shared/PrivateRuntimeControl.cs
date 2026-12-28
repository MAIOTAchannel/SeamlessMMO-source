using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Seamless.RuntimeOperations;

/// <summary>Optional same-Windows-user control. Acceptance never asserts persistence.</summary>
internal sealed class PrivateRuntimeControl : IDisposable
{
    internal const int MaximumBytes = 4096;
    private readonly CancellationTokenSource _stop = new();
    private readonly string _pipeName, _controlId;
    private readonly byte[] _token;
    private readonly Action _onStop;
    private readonly int _pid;
    private readonly string _startUtc;
    private readonly Task _listener;
    private int _requested;
    internal bool StopRequested => Volatile.Read(ref _requested) != 0;

    internal static PrivateRuntimeControl? StartFromEnvironment(Action onStop)
        => Start(Environment.GetEnvironmentVariable, onStop);

    internal static PrivateRuntimeControl? Start(Func<string, string?> read, Action onStop)
    {
        string? pipe = read("SEAMLESS_RUNTIME_CONTROL_PIPE"), token = read("SEAMLESS_RUNTIME_CONTROL_TOKEN"), id = read("SEAMLESS_RUNTIME_CONTROL_ID");
        if (pipe is null && token is null && id is null) return null;
        if (!ValidName(pipe) || !ValidName(id) || token is null || Encoding.UTF8.GetByteCount(token) is < 32 or > 256)
            throw new InvalidOperationException("PrivateRuntimeControlConfigurationInvalid");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("PrivateRuntimeControlRequiresWindows");
        return new(pipe!, token, id!, onStop);
    }

    private static bool ValidName(string? name) => name != null && Regex.IsMatch(name, "\\A[A-Za-z0-9._-]{1,128}\\z", RegexOptions.CultureInvariant);

    private PrivateRuntimeControl(string pipe, string token, string id, Action onStop)
    {
        _pipeName = pipe; _token = Encoding.UTF8.GetBytes(token); _controlId = id; _onStop = onStop;
        using var process = Process.GetCurrentProcess(); _pid = process.Id;
        _startUtc = process.StartTime.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        // Create synchronously so invalid/occupied names fail startup instead of silently losing control.
        var first = CreatePipe(); _listener = Listen(first);
    }

    private NamedPipeServerStream CreatePipe() => new(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, MaximumBytes, MaximumBytes);

    private async Task Listen(NamedPipeServerStream first)
    {
        NamedPipeServerStream? next = first;
        try
        {
            while (!_stop.IsCancellationRequested && !StopRequested)
            {
                using var pipe = next ?? CreatePipe(); next = null;
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    byte[] bytes = await ReadLine(pipe, deadline.Token).ConfigureAwait(false);
                    bool accepted = Matches(bytes);
                    byte[] reply = JsonSerializer.SerializeToUtf8Bytes(new { accepted, saveConfirmed = false, processId = _pid, controlId = _controlId });
                    await pipe.WriteAsync(reply, deadline.Token).ConfigureAwait(false);
                    await pipe.WriteAsync(new byte[] { 10 }, deadline.Token).ConfigureAwait(false);
                    await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
                    if (accepted && Interlocked.Exchange(ref _requested, 1) == 0) _onStop();
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or InvalidDataException) { }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally { next?.Dispose(); }
    }

    private bool Matches(byte[] bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        JsonElement root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;
        string[] keys = ["protocolVersion", "command", "controlId", "processId", "processStartUtc", "token"];
        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != keys.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != keys.Length || properties.Any(p => !keys.Contains(p.Name, StringComparer.Ordinal))) return false;
        if (root.GetProperty("protocolVersion").ValueKind != JsonValueKind.Number || root.GetProperty("processId").ValueKind != JsonValueKind.Number ||
            !root.GetProperty("protocolVersion").TryGetInt32(out int version) || version != 1 ||
            !root.GetProperty("processId").TryGetInt32(out int pid) || pid != _pid) return false;
        foreach (string key in keys.Where(k => k is not ("protocolVersion" or "processId")))
            if (root.GetProperty(key).ValueKind != JsonValueKind.String) return false;
        string? token = root.GetProperty("token").GetString();
        return root.GetProperty("command").GetString() == "Stop" && root.GetProperty("controlId").GetString() == _controlId &&
            root.GetProperty("processStartUtc").GetString() == _startUtc && token != null &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), _token);
    }

    private static async Task<byte[]> ReadLine(Stream stream, CancellationToken ct)
    {
        using var memory = new MemoryStream(); var one = new byte[1];
        while (memory.Length < MaximumBytes)
        {
            if (await stream.ReadAsync(one, ct).ConfigureAwait(false) == 0) throw new InvalidDataException();
            if (one[0] == 10) return memory.ToArray();
            memory.WriteByte(one[0]);
        }
        throw new InvalidDataException();
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener.GetAwaiter().GetResult(); }
        finally { CryptographicOperations.ZeroMemory(_token); _stop.Dispose(); }
    }
}
