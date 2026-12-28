using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = null);
var app = builder.Build();
app.MapPost("/dto", (Contract value) => Results.Ok(value));
app.MapPost("/strict", async (HttpRequest request) =>
{
    try
    {
        using var doc = await JsonDocument.ParseAsync(request.Body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return Results.Ok(new { Outcome = "InvalidInput" });
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!found.Add(property.Name) || property.Name != "Int") return Results.Ok(new { Outcome = "InvalidInput" });
        }
        if (found.Count != 1) return Results.Ok(new { Outcome = "InvalidInput" });
        var value = JsonSerializer.Deserialize<Contract>(root.GetRawText(), new JsonSerializerOptions { PropertyNamingPolicy = null, PropertyNameCaseInsensitive = false });
        return Results.Ok(value);
    }
    catch (JsonException) { return Results.Ok(new { Outcome = "InvalidInput" }); }
});
await app.StartAsync();
using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
var vectors = new List<(string Name, string Path, byte[] Bytes)>();
void Add(string name, string json, string path = "/dto") => vectors.Add((name, path, Encoding.UTF8.GetBytes(json)));
void Fields(string name, params string[] values)
{
    foreach (string value in values) Add(name + " " + value, "{" + JsonSerializer.Serialize(name) + ":" + value + "}");
}
Add("defaults", "{}");
Add("root null", "null");
Add("root array", "[]");
Add("trailing bytes", "{} {}");
Add("comment", "{/*comment*/\"Int\":2}");
Add("trailing comma", "{\"Int\":2,}");
Add("unknown", "{\"Other\":[null,42,{\"x\":true}]}");
Add("known case insensitive", "{\"iNt\":3}");
Add("escaped member name", "{\"I\\u006et\":3}");
Add("non-ASCII ordinal casing match", "{\"GATEWAYINſtance\":\"yes\",\"Key\":\"other\"}");
Add("duplicate bad first", "{\"Int\":false,\"Int\":2}");
Add("duplicate bad last", "{\"Int\":2,\"Int\":false}");
Add("duplicate case aliases", "{\"Int\":2,\"INT\":3,\"Int\":4}");
Add("duplicate nested replaced", "{\"Child\":{\"Code\":3,\"Label\":\"first\"},\"Child\":{\"Code\":5}}");
Add("duplicate nested null", "{\"Child\":null,\"Child\":{\"Code\":5}}");
Add("duplicate nested invalid", "{\"Child\":{\"Label\":false},\"Child\":null}");
Add("duplicate arrays invalid", "{\"Numbers\":[0,false],\"Numbers\":[1]}");
Fields("Int", "0", "-0", "2.0", "2e0", "2147483647", "2147483648", "-2147483648", "-2147483649", "null", "false", "\"+2\"", "\"-0\"", "\"0002\"", "\"-0002\"", "\"+0002\"", "\"\\u002B2\"", "\" 2\"", "\"2 \"", "\"2e0\"", "\"2.0\"", "\"+-2\"", "\"2\\u0000\"", "\"\"", "+2", "02");
Fields("Long", "9223372036854775807", "-9223372036854775808", "9223372036854775808", "\"+9223372036854775807\"", "\"-9223372036854775809\"");
Fields("Unsigned", "0", "-0", "-1", "18446744073709551615", "18446744073709551616", "\"+2\"", "\"-0\"", "\"02\"");
Fields("Flag", "true", "false", "\"true\"", "null", "1");
Fields("Maybe", "null", "\"+1\"", "false");
Fields("Text", "\"ø\"", "\"\\uD83D\\uDE00\"", "\"\\uD800\"", "\"\\uDE00\"", "null", "1");
Add("ignored bad surrogate", "{\"Unknown\":\"\\uD800\"}");
Add("bad surrogate key", "{\"\\uD800\":2}");
Add("ignored surrogate key nested", "{\"Unknown\":{\"\\uD800\":2}}");
vectors.Add(("invalid UTF8 string", "/dto", [.. Encoding.ASCII.GetBytes("{\"Text\":\""), 0xc0, 0xaf, .. Encoding.ASCII.GetBytes("\"}")]));
vectors.Add(("invalid UTF8 skipped", "/dto", [.. Encoding.ASCII.GetBytes("{\"Unknown\":\""), 0xc0, 0xaf, .. Encoding.ASCII.GetBytes("\"}")]));
vectors.Add(("invalid UTF8 property", "/dto", [.. Encoding.ASCII.GetBytes("{\""), 0xc0, 0xaf, .. Encoding.ASCII.GetBytes("\":false}")]));
Fields("Numbers", "null", "[]", "[1,\"+02\",-3]", "[null]", "{}");
Fields("Children", "null", "[null,{\"Code\":3}]", "[1]");
Fields("Choice", "0", "1", "77", "255", "256", "-1", "1.0", "\"1\"", "\"First\"", "null");
Fields("Id", "\"00112233-4455-6677-8899-AABBCCDDEEFF\"", "\"00112233445566778899aabbccddeeff\"", "\"{00112233-4455-6677-8899-aabbccddeeff}\"", "\" 00112233-4455-6677-8899-aabbccddeeff\"", "\"00112233\\u002d4455-6677-8899-aabbccddeeff\"", "null", "1");
Fields("When", "\"2025-03-01\"", "\"2025-03-01T12:30\"", "\"2025-03-01T12:30Z\"", "\"2025-03-01T12:30:59.0123000Z\"", "\"2025-03-01T12:30:59.0123456789012345+13:30\"", "\"2025-03-01T12:30:59.01234567890123456Z\"", "\"2025-03-01T12:30:59-00:00\"", "\"2025-03-01T12:30:59+14:01\"", "\"2025-03-01T12:30:59+02\"", "\"2025-03-01t12:30:00z\"", "\"2025-03-01 12:30:00Z\"", "\"2025-02-29T00:00:00Z\"", "\"2024-02-29T24:00:00Z\"", "\"0001-01-01T00:00:00+00:01\"", "\"9999-12-31T23:59:59-00:01\"", "null");
Fields("Date", "\"2025-03-01\"", "\"2025-03-01T12:30Z\"", "\"2025-03-01T12:30:59+02:00\"", "null");
foreach (var depth in new[] {63,64,65}) Add("depth " + depth, "{\"Unknown\":" + new string('[', depth - 1) + "0" + new string(']', depth - 1) + "}");
Add("strict success", "{\"Int\":8}", "/strict");
Add("strict case", "{\"int\":8}", "/strict");
Add("strict duplicate", "{\"Int\":8,\"Int\":9}", "/strict");
Add("strict quoted", "{\"Int\":\"8\"}", "/strict");
Add("strict extra", "{\"Int\":8,\"Other\":0}", "/strict");
Add("strict malformed", "{", "/strict");

Fields("Int", "\"000000000000000000000000000000000000000000002\"", "\"１２\"", "\"+0\"");
Fields("When", "\"2025-03-01T12:30:59+0200\"", "\"2025-03-01Z\"", "\"2025-03-01T12:30.5Z\"", "\"2025-03-01T12:30:60Z\"", "\"2025-03-01T12:30:59,5Z\"", "\"2025-03-01T12:30:59+14\"", "\"2025-03-01T12:30:59.000000001Z\"");
Fields("Date", "\"0001-01-01T00:00:00+00:01\"", "\"9999-12-31T23:59:59-00:01\"");
Add("unknown oversized number", "{\"Unknown\":1e1000000}");
Add("empty application body", "");
Add("strict null", "{\"Int\":null}", "/strict");
Add("strict escaped member", "{\"I\\u006et\":8}", "/strict");
Add("strict invalid escaped member", "{\"\\uD800\":8}", "/strict");
Add("strict invalid escaped member with valid member", "{\"Int\":8,\"\\uD800\":9}", "/strict");
Add("strict unknown before invalid member", "{\"Other\":8,\"\\uD800\":9}", "/strict");
vectors.Add(("strict invalid UTF8 property", "/strict", [.. Encoding.ASCII.GetBytes("{\""), 0xc0, 0xaf, .. Encoding.ASCII.GetBytes("\":false}")]));
vectors.Add(("invalid UTF8 property with escape", "/dto", [.. Encoding.ASCII.GetBytes("{\"\\u0054"), 0xc0, 0xaf, .. Encoding.ASCII.GetBytes("\":false}")]));
Fields("Text", "\"+2\"", "\" 2\"", "\"2.0\"", "\"2e0\"", "\"0002\"");
Fields("Date", "\"2025-03-01T12:30:59+14:01\"", "\"2025-03-01T12:30:59+15:00\"");
vectors.Add(("strict invalid UTF8 value", "/strict", [.. Encoding.ASCII.GetBytes("{\"Int\":\""), 0xc0, 0xaf, .. Encoding.ASCII.GetBytes("\"}")]));
Add("strict invalid UTF16 escape value", "{\"Int\":\"\\uD800\"}", "/strict");
var results = new List<object>();
foreach (var (name, path, bytes) in vectors)
{
    using var content = new ByteArrayContent(bytes);
    content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
    using var response = await client.PostAsync(path, content);
    results.Add(new { name, path, bodyHex = Convert.ToHexString(bytes).ToLowerInvariant(), status = (int)response.StatusCode, body = await response.Content.ReadAsStringAsync() });
}
await File.WriteAllTextAsync(args[0], JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"Measured {results.Count} ASP.NET vectors");
await app.StopAsync();

enum Selection : byte { First = 0, Second = 1 }
sealed class Nested
{
    public int Code { get; set; } = 7;
    public string? Label { get; set; } = "default";
}
sealed class Contract
{
    public int Int { get; set; }
    public long Long { get; set; }
    public ulong Unsigned { get; set; }
    public bool Flag { get; set; }
    public int? Maybe { get; set; }
    public string? Text { get; set; }
    public Nested? Child { get; set; }
    public int[]? Numbers { get; set; }
    public Nested?[]? Children { get; set; }
    public Selection Choice { get; set; }
    public Guid Id { get; set; }
    public DateTimeOffset When { get; set; }
    public DateTime Date { get; set; }
    public string? GatewayInstance { get; set; }
    public string? Key { get; set; }
}
