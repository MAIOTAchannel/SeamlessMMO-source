using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StarterTown.RemoteLoad;

internal sealed record DiscoveryZoneIdentity(int Id, string Name, string MetricsUri, int ProcessId,
    DateTimeOffset ProcessStartUtc, string ExePath, string ExeSha256, string BuildSha256,
    string ZoneManagerId, long RuntimeGeneration);
internal sealed record DiscoveryIdentityDocument(int SchemaVersion, DateTimeOffset ParentEvidenceCapturedUtc,
    string ParentEvidenceSha256, DiscoveryZoneIdentity[] Zones);
internal sealed record DiscoveryConfiguration(Uri AuthUri, string GatewayHost, int GatewayPort, string ConnectionKey,
    DiscoveryIdentityDocument Identity, string InputSha256, string PostIdentityPath, string Output)
{
    internal static readonly JsonSerializerOptions IdentityJson = new(Configuration.JsonOptions)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    internal static DiscoveryConfiguration Read(string[] args)
    {
        string[] allowed = ["--identity-manifest", "--post-identity-manifest", "--output"];
        var options = new Dictionary<string, string>();
        if (args.Length != 7 || args[0] != "--discover-only") throw new ToolFailure("ExplicitDiscoveryOptionsRequired");
        for (int i = 1; i < args.Length; i += 2)
            if (!allowed.Contains(args[i]) || args[i + 1].StartsWith("--") || !options.TryAdd(args[i], args[i + 1])) throw new ToolFailure("InvalidDiscoveryOption");
        string Env(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } value ? value : throw new ToolFailure("MissingEnvironment:" + key);
        if (!Uri.TryCreate(Env("STAGE6_AUTH_URL"), UriKind.Absolute, out var auth) || auth.Scheme != "https" || !string.IsNullOrEmpty(auth.UserInfo) || !string.IsNullOrEmpty(auth.Query) || !string.IsNullOrEmpty(auth.Fragment)) throw new ToolFailure("AuthHttpsRequired");
        string host = Env("STAGE6_GATEWAY_HOST"), key = Env("STAGE6_CONNECTION_KEY");
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || key.Length > 256 || !int.TryParse(Env("STAGE6_GATEWAY_PORT"), out int port) || port is < 1 or > 65535) throw new ToolFailure("InvalidGatewayConfiguration");
        var (identity, hash) = ReadIdentity(options["--identity-manifest"]);
        var config = new DiscoveryConfiguration(auth, host, port, key, identity, hash,
            Path.GetFullPath(options["--post-identity-manifest"]), Path.GetFullPath(options["--output"]));
        config.ValidateStart(); return config;
    }
    internal void ValidateStart()
    {
        ValidateIdentity(Identity, DateTimeOffset.UtcNow);
        if (Directory.Exists(Output) || File.Exists(Output)) throw new ToolFailure("OutputAlreadyExists");
        if (File.Exists(PostIdentityPath) || Directory.Exists(PostIdentityPath)) throw new ToolFailure("PostIdentityMustBeAbsentAtStart");
        string outputPrefix = Path.TrimEndingDirectorySeparator(Output) + Path.DirectorySeparatorChar;
        if (PostIdentityPath.Equals(Output, StringComparison.OrdinalIgnoreCase) || PostIdentityPath.StartsWith(outputPrefix, StringComparison.OrdinalIgnoreCase)) throw new ToolFailure("PostIdentityMustBeExternal");
    }
    internal static (DiscoveryIdentityDocument Identity, string Hash) ReadIdentity(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is 0 or > 1024 * 1024) throw new ToolFailure("IdentityDocumentBudgetExceeded");
            using var buffer = new MemoryStream(); stream.CopyTo(buffer); byte[] bytes = buffer.ToArray();
            // Duplicate keys would hide a changed tuple, even with unknown-field refusal.
            using var json = JsonDocument.Parse(bytes); CheckUniqueKeys(json.RootElement);
            var identity = JsonSerializer.Deserialize<DiscoveryIdentityDocument>(bytes, IdentityJson) ?? throw new ToolFailure("InvalidIdentityDocument");
            return (identity, Convert.ToHexString(SHA256.HashData(bytes)));
        }
        catch (ToolFailure) { throw; }
        catch { throw new ToolFailure("InvalidIdentityDocument"); }
    }
    private static void CheckUniqueKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in element.EnumerateObject()) { if (!names.Add(p.Name)) throw new ToolFailure("DuplicateIdentityField"); CheckUniqueKeys(p.Value); }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) CheckUniqueKeys(item);
    }
    internal static bool CanonicalBoot(string? value) => value != null && Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty && value == id.ToString("N");
    internal static void ValidateIdentity(DiscoveryIdentityDocument doc, DateTimeOffset now)
    {
        bool Hash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
        if (doc.SchemaVersion != 1 || doc.ParentEvidenceCapturedUtc == default || doc.ParentEvidenceCapturedUtc.Offset != TimeSpan.Zero || doc.ParentEvidenceCapturedUtc > now ||
            (now - doc.ParentEvidenceCapturedUtc).TotalSeconds > 120 || !Hash(doc.ParentEvidenceSha256) || doc.Zones == null || doc.Zones.Any(z => z == null)) throw new ToolFailure("InvalidOrStaleParentIdentity");
        string[] names = ["StarterTown", "StarterTownWest", "StarterTownEast", "StarterTownSouth"];
        if (doc.Zones.Length != 4 || !doc.Zones.Select(z => z.Id).Order().SequenceEqual(new[] { 21, 22, 23, 24 }) ||
            doc.Zones.Select(z => z.ProcessId).Distinct().Count() != 4 || doc.Zones.Select(z => z.ZoneManagerId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 4 ||
            doc.Zones.Select(z => z.MetricsUri).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 4) throw new ToolFailure("FourUniqueDiscoveryIdentitiesRequired");
        foreach (var z in doc.Zones)
            if (z.Name != names[z.Id - 21] || z.ProcessId <= 0 || z.ProcessStartUtc == default || z.ProcessStartUtc.Offset != TimeSpan.Zero || z.ProcessStartUtc > doc.ParentEvidenceCapturedUtc ||
                string.IsNullOrWhiteSpace(z.ExePath) || !Path.IsPathFullyQualified(z.ExePath) || !Hash(z.ExeSha256) || !Hash(z.BuildSha256) ||
                !Guid.TryParseExact(z.ZoneManagerId, "D", out var manager) || manager == Guid.Empty || z.RuntimeGeneration <= 0 ||
                !Uri.TryCreate(z.MetricsUri, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || uri.AbsolutePath != "/metrics") throw new ToolFailure("InvalidDiscoveryZoneIdentity");
    }
    internal static void ValidatePost(DiscoveryIdentityDocument before, DiscoveryIdentityDocument after, DateTimeOffset zeroAt, DateTimeOffset now)
    {
        ValidateIdentity(after, now);
        if (after.ParentEvidenceCapturedUtc < zeroAt || after.ParentEvidenceCapturedUtc <= before.ParentEvidenceCapturedUtc ||
            after.ParentEvidenceSha256 == before.ParentEvidenceSha256 || !before.Zones.OrderBy(z => z.Id).SequenceEqual(after.Zones.OrderBy(z => z.Id))) throw new ToolFailure("ParentIdentityRecheckMismatch");
    }
}

// No CLI knobs weaken these freshness bounds; controlled fixtures may use a shorter internal wait.
internal sealed record DiscoveryBounds(double AdmissionSeconds = 120, double CleanupSeconds = 60,
    double PostSeconds = 120, double MetricCadenceSeconds = 5, double MetricGapSeconds = 12);
