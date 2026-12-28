#nullable enable
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seamless.BotClient;
internal sealed class Profile
{
    public string AuthUrl { get; set; } = "http://localhost:7070";
    public string AuthTransport { get; set; } = "native";
    public string GatewayHost { get; set; } = "localhost";
    public int GatewayPort { get; set; } = 9050;
    public bool PrepareOnlineRun { get; set; }
    public int MaxReconnectAttempts { get; set; } = 5;
}

internal sealed class Group
{
    public string Name { get; set; } = "";
    public int Count { get; set; } = 1;
    public string Behavior { get; set; } = "idle";

    [JsonConverter(typeof(ParameterConverter))]
    public Dictionary<string, string> Params { get; set; } = [];
    public int Zone { get; set; } = 21;
    public double RampPerSecond { get; set; } = 1;
}

internal sealed class ParameterConverter : JsonConverter<Dictionary<string, string>>
{
    public override Dictionary<string, string> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("params must be an object");
        var result = new Dictionary<string, string>();
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            if (p.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("params values must be scalar");
            result.Add(p.Name, p.Value.ToString());
        }

        return result;
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, string> value, JsonSerializerOptions options) => JsonSerializer.Serialize(writer, value, options);
}

internal sealed class Scenario
{
    public List<Group> Groups { get; set; } = [];
}

internal static class Config
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };
    public static readonly string[] Behaviors = ["idle", "wander", "commute", "follow", "fight", "hunt", "churn"];
    public static readonly string[] Presets = ["scatter", "commute", "fight-with-me", "town-mix", "churn"];
    static Group G(string name, int n, string behavior, int zone = 21, Dictionary<string, string>? p = null) => new()
    {
        Name = name,
        Count = n,
        Behavior = behavior,
        Zone = zone,
        Params = p ?? []
    };
    static Dictionary<string, string> Route(string ax, string az, string bx, string bz) => new()
    {
        ["ax"] = ax,
        ["az"] = az,
        ["bx"] = bx,
        ["bz"] = bz
    };
    public static Scenario LoadScenario(string value)
    {
        var groups = value switch
        {
            "scatter" => new List<Group>
            {
                G("town", 2, "wander"),
                G("west", 2, "wander", 22),
                G("east", 2, "wander", 23),
                G("south", 2, "wander", 24)
            },
            "commute" => new List<Group>
            {
                G("west", 2, "commute", 22, Route("-240", "100", "-270", "100")),
                G("east", 2, "commute", 21, Route("-25", "0", "5", "0")),
                G("south", 2, "commute", 24, Route("-35", "-85", "-35", "-115"))
            },
            "fight-with-me" => [G("fighters", 4, "fight")],
            "town-mix" => [G("idle", 2, "idle"), G("wander", 2, "wander"), G("commute", 2, "commute", 21, Route("-25", "0", "5", "0")), G("hunt", 2, "hunt")],
            "churn" => [G("churn", 4, "churn", p: new() { ["seconds"] = "8" })],
            _ => null
        };
        var scenario = groups == null ? JsonSerializer.Deserialize<Scenario>(File.ReadAllText(value), Json) ?? throw new ArgumentException("Empty scenario") : new Scenario
        {
            Groups = groups
        };
        Validate(scenario);
        return scenario;
    }

    public static void Validate(Scenario s)
    {
        if (s.Groups.Count == 0 || s.Groups.Select(g => g.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != s.Groups.Count)
            throw new ArgumentException("Groups must be nonempty and unique");
        foreach (var g in s.Groups)
        {
            if (string.IsNullOrWhiteSpace(g.Name) || g.Name.Any(char.IsWhiteSpace) || g.Count < 0 || !Behaviors.Contains(g.Behavior) || g.Zone is < 21 or > 24 || !double.IsFinite(g.RampPerSecond) || g.RampPerSecond <= 0 || g.Params == null)
                throw new ArgumentException("Invalid group");
            foreach (var(key, value)in g.Params)
            {
                if (key is "stayInZone" or "solo")
                {
                    if (!bool.TryParse(value, out _))
                        throw new ArgumentException("Invalid stayInZone");
                    continue;
                }

                if (key is not ("radius" or "seconds" or "ax" or "az" or "bx" or "bz") || !double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v) || Math.Abs(v) > 100000 || (key is "radius" or "seconds" && v <= 0))
                    throw new ArgumentException("Invalid behavior parameter");
            }
        }
    }

    public static bool IsLoopback(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
    public static void ValidateProfile(Profile p, bool allowRemote)
    {
        if (!Uri.TryCreate(p.AuthUrl, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https") || !string.IsNullOrEmpty(u.UserInfo) || p.GatewayPort is < 1 or > 65535 || p.AuthTransport is not ("native" or "grpc-web") || p.MaxReconnectAttempts is < 0 or > 100)
            throw new ArgumentException("Invalid profile");
        if (!allowRemote && (!IsLoopback(u.Host) || !IsLoopback(p.GatewayHost)))
            throw new ArgumentException($"Remote endpoint refused: Auth={u.GetLeftPart(UriPartial.Authority)}, Gateway={p.GatewayHost}:{p.GatewayPort}");
    }

    public static void ValidateLimit(int count, int max)
    {
        if (max < 1 || count < 0 || count > max)
            throw new ArgumentException($"Bot limit exceeded: {count}/{max}");
    }

    public static bool CanAdd(int current, int requested, int max) =>
        current >= 0 && requested > 0 && max >= current && requested <= max - current;

    public static void ValidateGroupLimit(IEnumerable<Group> groups, int max)
    {
        if (max < 1)
            throw new ArgumentException("Invalid bot limit");
        int total = 0;
        foreach (var group in groups)
        {
            if (group.Count < 0 || group.Count > max - total)
                throw new ArgumentException("Bot limit exceeded");
            total += group.Count;
        }
    }

    public static string ProfileKey(Profile p) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{p.AuthUrl}|{p.GatewayHost}|{p.GatewayPort}")))[..20];
}

internal sealed class AuthGate
{
    public int RegisterFailures { get; private set; }
    public int LoginFailures { get; private set; }
    public int Failures => Math.Max(RegisterFailures, LoginFailures);
    public bool Stopped => RegisterFailures >= 3 || LoginFailures >= 3;

    public void Observe(bool success, bool registration = false)
    {
        if (success)
        {
            LoginFailures = 0;
            return;
        }
        if (registration)
            RegisterFailures++;
        else
            LoginFailures++;
    }

    public void RegistrationSucceeded() => RegisterFailures = 0;
}
