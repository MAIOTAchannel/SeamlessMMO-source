using System.Text.Json;
using Seamless.LoadTest;

if (!TryParse(args, out RelayOptions? options, out string error))
{
    Console.Error.WriteLine(error);
    Console.Error.WriteLine("Usage: --listen-port <udp> --target-port <udp> --state-json <path> [--one-way-latency-ms <n>] [--loss-percent <0..100>]");
    return 2;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
RelayOptions configured = options!;
using LossyUdpRelay relay = LossyUdpRelay.Start(configured.ListenPort, configured.TargetPort, configured.LossPercent, configured.OneWayLatencyMs);

try
{
    while (!cancellation.IsCancellationRequested)
    {
        WriteState(configured, relay, ready: true);
        await Task.Delay(250, cancellation.Token);
    }
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
}
finally
{
    WriteState(configured, relay, ready: false);
}

return 0;

static void WriteState(RelayOptions options, LossyUdpRelay relay, bool ready)
{
    string? directory = Path.GetDirectoryName(options.StateJsonPath);
    if (!string.IsNullOrWhiteSpace(directory))
        Directory.CreateDirectory(directory);
    string temporary = options.StateJsonPath + ".tmp";
    File.WriteAllText(temporary, JsonSerializer.Serialize(new RelayState(
        ready, relay.Port, options.TargetPort, options.OneWayLatencyMs, options.LossPercent,
        relay.Forwarded, relay.Dropped, DateTime.UtcNow)));
    File.Move(temporary, options.StateJsonPath, overwrite: true);
}

static bool TryParse(string[] args, out RelayOptions? options, out string error)
{
    int listenPort = 0;
    int targetPort = 0;
    int latency = 0;
    double loss = 0;
    string statePath = string.Empty;
    for (int index = 0; index < args.Length; index++)
    {
        string key = args[index];
        if (index + 1 >= args.Length)
        {
            options = null;
            error = $"Missing value for {key}.";
            return false;
        }
        string value = args[++index];
        switch (key)
        {
            case "--listen-port": int.TryParse(value, out listenPort); break;
            case "--target-port": int.TryParse(value, out targetPort); break;
            case "--one-way-latency-ms": int.TryParse(value, out latency); break;
            case "--loss-percent": double.TryParse(value, out loss); break;
            case "--state-json": statePath = Path.GetFullPath(value); break;
            default:
                options = null;
                error = $"Unknown option: {key}.";
                return false;
        }
    }
    if (listenPort is <= 0 or > ushort.MaxValue || targetPort is <= 0 or > ushort.MaxValue || latency < 0 ||
        loss is < 0 or > 100 || string.IsNullOrWhiteSpace(statePath))
    {
        options = null;
        error = "Ports, latency, loss, or state path are invalid.";
        return false;
    }
    options = new RelayOptions(listenPort, targetPort, latency, loss, statePath);
    error = string.Empty;
    return true;
}

internal sealed record RelayOptions(int ListenPort, int TargetPort, int OneWayLatencyMs, double LossPercent, string StateJsonPath);
internal sealed record RelayState(bool Ready, int ListenPort, int TargetPort, int OneWayLatencyMs, double LossPercent, long Forwarded, long Dropped, DateTime UpdatedUtc);
