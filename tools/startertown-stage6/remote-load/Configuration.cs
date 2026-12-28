using System.Text.Json;

namespace StarterTown.RemoteLoad;

internal sealed record ZoneTarget(int Id, string Name, string MetricsUri, int ProcessId,
    DateTimeOffset ProcessStartUtc, string BuildSha256, string BootLifecycleId, string ZoneManagerId, long RuntimeGeneration);

internal sealed record Configuration(Uri AuthUri, string GatewayHost, int GatewayPort, string ConnectionKey,
    ZoneTarget[] Zones, int DurationSeconds, int InputHz, int SaveEverySeconds, string Output, bool ClosureFocused = false)
{
    internal static Configuration Read(string[] args)
    {
        var allowed = new HashSet<string> { "--manifest", "--duration-seconds", "--input-hz", "--save-every-seconds", "--output" };
        var seen = new HashSet<string>();
        if (args.Length < 1 || args[0] != "--run") throw new ToolFailure("ExplicitRunRequired");
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--closure-focused") { if (!seen.Add(args[i])) throw new ToolFailure("InvalidOrDuplicateOption"); continue; }
            if (!allowed.Contains(args[i]) || !seen.Add(args[i]) || i + 1 >= args.Length || args[i + 1].StartsWith("--")) throw new ToolFailure("InvalidOrDuplicateOption");
            i++;
        }
        string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value : throw new ToolFailure("MissingEnvironment:" + name);
        string Option(string flag, string fallback)
        {
            int at = Array.IndexOf(args, flag);
            return at < 0 ? fallback : at + 1 < args.Length ? args[at + 1] : throw new ToolFailure("MissingOptionValue");
        }
        int Number(string flag, int fallback, int min, int max) => int.TryParse(Option(flag, fallback.ToString()), out int n) && n >= min && n <= max
            ? n : throw new ToolFailure("InvalidOption:" + flag);
        if (!Uri.TryCreate(Required("STAGE6_AUTH_URL"), UriKind.Absolute, out var auth) || auth.Scheme != "https" || !string.IsNullOrEmpty(auth.UserInfo) || !string.IsNullOrEmpty(auth.Query) || !string.IsNullOrEmpty(auth.Fragment))
            throw new ToolFailure("AuthHttpsRequired");
        if (!int.TryParse(Required("STAGE6_GATEWAY_PORT"), out int port) || port is < 1 or > 65535) throw new ToolFailure("InvalidGatewayPort");
        var zones = JsonSerializer.Deserialize<ZoneTarget[]>(File.ReadAllText(Option("--manifest", "")), JsonOptions) ?? [];
        ValidateZones(zones);
        string output = Path.GetFullPath(Option("--output", "outputs/startertown-zone-stage6-20261001/remote-load-validation/run-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")));
        if (Directory.Exists(output)) throw new ToolFailure("OutputAlreadyExists");
        string host = Required("STAGE6_GATEWAY_HOST"), key = Required("STAGE6_CONNECTION_KEY");
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || key.Length > 256) throw new ToolFailure("InvalidGatewayConfiguration");
        int seconds = Number("--duration-seconds", 1800, 5, 1800), cadence = Number("--save-every-seconds", 0, 0, 3600);
        if (cadence > 0 && cadence >= seconds) throw new ToolFailure("SaveCadenceExceedsObservation");
        int input = Number("--input-hz", 10, 1, 30); bool closure = seen.Contains("--closure-focused");
        ValidateComparison(closure, seconds, cadence, input);
        return new(auth, host, port, key, zones, seconds, input, cadence, output, closure);
    }

    internal static void ValidateComparison(bool closure, int seconds, int cadence, int input)
    { if (closure && (seconds != 30 || cadence != 0 || input != 10)) throw new ToolFailure("InvalidClosureFocusedConfiguration"); }

    internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    internal static void ValidateZones(ZoneTarget[] zones)
    {
        string[] names = ["StarterTown", "StarterTownWest", "StarterTownEast", "StarterTownSouth"];
        if (zones.Length != 4 || !zones.Select(z => z.Id).Order().SequenceEqual(new[] { 21, 22, 23, 24 })) throw new ToolFailure("FourExactZoneIdsRequired");
        if (zones.Select(z => z.MetricsUri).Distinct().Count() != 4 || zones.Select(z => z.ProcessId).Distinct().Count() != 4 || zones.Select(z => z.BootLifecycleId).Distinct().Count() != 4 || zones.Select(z => z.ZoneManagerId).Distinct().Count() != 4)
            throw new ToolFailure("DuplicateZoneIdentity");
        foreach (var z in zones)
        {
            if (z.Name != names[z.Id - 21] || z.ProcessId <= 0 || z.ProcessStartUtc == default || z.ProcessStartUtc > DateTimeOffset.UtcNow ||
                z.BuildSha256.Length != 64 || !z.BuildSha256.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(z.BootLifecycleId) || z.BootLifecycleId.Length > 128 ||
                !Guid.TryParseExact(z.ZoneManagerId, "D", out var manager) || manager == Guid.Empty || z.RuntimeGeneration <= 0 ||
                !Uri.TryCreate(z.MetricsUri, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || uri.AbsolutePath != "/metrics")
                throw new ToolFailure("InvalidZoneManifest");
        }
    }
}

internal sealed class ToolFailure(string code) : Exception(code)
{
    internal string Code { get; } = code;
}
