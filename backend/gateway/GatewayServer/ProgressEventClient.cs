using System.Text;
using System.Text.Json;
using Seamless.Progression;

namespace GatewayServer;

/// <summary>Single-purpose Zone event transport. It never retries or acknowledges journal data.</summary>
internal sealed class ProgressEventClient : IDisposable
{
    private const int MaxJsonBytes = 4096;
    private const int MaxResponseBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _slots;
    private readonly int _capacity;
    private readonly TimeSpan _queueTimeout;
    private readonly TimeSpan _requestTimeout;
    private int _pending;

    internal ProgressEventClient(Uri origin, string secret, HttpMessageHandler? handler = null, int concurrency = 16,
        int queueCapacity = 32, TimeSpan? queueTimeout = null, TimeSpan? requestTimeout = null)
    {
        if (!origin.IsAbsoluteUri || origin.Scheme is not ("http" or "https") || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 || origin.AbsolutePath != "/") throw new ArgumentException("A Progress HTTP origin is required.", nameof(origin));
        if (string.IsNullOrWhiteSpace(secret) || concurrency is < 1 or > 256 || queueCapacity is < 0 or > 4096) throw new ArgumentException("Invalid event transport configuration.");
        _queueTimeout = queueTimeout ?? TimeSpan.FromSeconds(1); _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(3);
        if (_queueTimeout <= TimeSpan.Zero || _requestTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException();
        _capacity = checked(concurrency + queueCapacity);
        _slots = new SemaphoreSlim(concurrency, concurrency);
        _http = handler is null
            ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            : new HttpClient(handler, disposeHandler: false);
        _http.BaseAddress = origin; _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.Add("X-Progress-Secret", secret);
    }

    internal async Task<ProgressServerEventResponse> ExecuteAsync(byte[]? savedBytes, string trustedZoneId, CancellationToken ct)
    {
        if (savedBytes is null) return Fail("InvalidInput", string.Empty);
        byte[] frozenBytes = savedBytes.ToArray(); // journal bytes are copied before any await and are never reserialized.
        if (!ZoneProgressEventDecoder.TryDecode(frozenBytes, out ProgressServerEventEnvelope request) || !string.Equals(request.ZoneId, trustedZoneId, StringComparison.Ordinal))
            return Fail("InvalidInput", request.EventId);
        if (!TrySerializeForTransport(request, out byte[] body)) return Fail("InvalidInput", request.EventId);
        if (!TryReserve()) return Fail("Busy", request.EventId);
        bool acquired = false;
        try
        {
            using CancellationTokenSource queue = CancellationTokenSource.CreateLinkedTokenSource(ct);
            queue.CancelAfter(_queueTimeout);
            try { await _slots.WaitAsync(queue.Token); acquired = true; }
            catch (OperationCanceledException) { return Fail("Busy", request.EventId); }
            using CancellationTokenSource requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestTimeout.CancelAfter(_requestTimeout);
            using HttpRequestMessage message = new(HttpMethod.Post, "/api/progress/events") { Content = new ByteArrayContent(body) };
            message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            message.Headers.Add("X-Progress-Zone-Id", trustedZoneId);
            using HttpResponseMessage response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, requestTimeout.Token);
            if (!response.IsSuccessStatusCode) return Fail("Unavailable", request.EventId);
            byte[] responseBytes = await ReadBoundedAsync(response.Content, requestTimeout.Token);
            return TryDeserializeStrict(responseBytes, out ProgressServerEventResponse? parsed) && IsAckEligible(parsed, request)
                ? parsed! : Fail("Unavailable", request.EventId);
        }
        catch (OperationCanceledException) { return Fail("Unavailable", request.EventId); }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidDataException) { return Fail("Unavailable", request.EventId); }
        finally
        {
            if (acquired) _slots.Release();
            Interlocked.Decrement(ref _pending);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength is long length && length > MaxResponseBytes) throw new InvalidDataException();
        await using Stream source = await content.ReadAsStreamAsync(ct); using MemoryStream output = new(); byte[] buffer = new byte[8192];
        while (true) { int read = await source.ReadAsync(buffer, ct); if (read == 0) break; if (output.Length + read > MaxResponseBytes) throw new InvalidDataException(); output.Write(buffer, 0, read); }
        return output.ToArray();
    }
    internal static bool TrySerializeForTransport(ProgressServerEventEnvelope request, out byte[] body)
    {
        body = JsonSerializer.SerializeToUtf8Bytes(request, Json);
        return body.Length <= MaxJsonBytes;
    }
    private static bool TryDeserializeStrict(ReadOnlySpan<byte> bytes, out ProgressServerEventResponse? response)
    {
        response = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes.ToArray());
            JsonElement root = document.RootElement;
            if (!HasExactProperties(root, ["Outcome", "Recorded", "EventId", "ProgressRevision", "ChangedDomains", "Player", "Message"]) ||
                root.GetProperty("Outcome").ValueKind != JsonValueKind.String ||
                root.GetProperty("Recorded").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                root.GetProperty("EventId").ValueKind != JsonValueKind.String ||
                !root.GetProperty("ProgressRevision").TryGetInt64(out _) ||
                !StringArray(root.GetProperty("ChangedDomains")) ||
                root.GetProperty("Message").ValueKind != JsonValueKind.String ||
                !Player(root.GetProperty("Player"))) return false;
            response = JsonSerializer.Deserialize<ProgressServerEventResponse>(bytes, Json);
            return response is not null;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
    private static bool Player(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return true;
        if (!HasExactProperties(value, ["CatalogVersion", "UserId", "ProgressRevision", "Gold", "Inventory", "Equipment", "DiscoveredItems", "Status", "ClaimedExperience", "Quests", "LearnedSkillIds", "SkillLoadout", "EnemyKills", "CatalogFingerprint"]) ||
            !value.GetProperty("CatalogVersion").TryGetInt32(out _) || value.GetProperty("UserId").ValueKind != JsonValueKind.String ||
            !value.GetProperty("ProgressRevision").TryGetInt64(out _) || !value.GetProperty("Gold").TryGetInt64(out _) ||
            !Inventory(value.GetProperty("Inventory")) || !Equipment(value.GetProperty("Equipment")) || !Discovered(value.GetProperty("DiscoveredItems")) ||
            !Status(value.GetProperty("Status")) || !value.GetProperty("ClaimedExperience").TryGetInt64(out _) || !Quests(value.GetProperty("Quests")) ||
            !StringArray(value.GetProperty("LearnedSkillIds")) || !StringArray(value.GetProperty("SkillLoadout")) || !EnemyKills(value.GetProperty("EnemyKills")) ||
            value.GetProperty("CatalogFingerprint").ValueKind != JsonValueKind.String) return false;
        return true;
    }
    private static bool Inventory(JsonElement value) => Array(value, item => HasExactProperties(item, ["StackId", "Slot", "ItemId", "DefinitionVersion", "Quantity"]) && item.GetProperty("StackId").ValueKind == JsonValueKind.String && item.GetProperty("Slot").TryGetInt32(out _) && item.GetProperty("ItemId").ValueKind == JsonValueKind.String && item.GetProperty("DefinitionVersion").TryGetInt32(out _) && item.GetProperty("Quantity").TryGetInt64(out _));
    private static bool Equipment(JsonElement value) => Array(value, item => HasExactProperties(item, ["EquipmentSlot", "StackId", "ItemId", "DefinitionVersion"]) && item.GetProperty("EquipmentSlot").TryGetInt32(out _) && item.GetProperty("StackId").ValueKind == JsonValueKind.String && item.GetProperty("ItemId").ValueKind == JsonValueKind.String && item.GetProperty("DefinitionVersion").TryGetInt32(out _));
    private static bool Discovered(JsonElement value) => Array(value, item => HasExactProperties(item, ["ItemId", "DefinitionVersion"]) && item.GetProperty("ItemId").ValueKind == JsonValueKind.String && item.GetProperty("DefinitionVersion").TryGetInt32(out _));
    private static bool Status(JsonElement value) => HasExactProperties(value, ["Level", "Experience", "UnspentSkillPoints", "CharacterClass"]) && value.GetProperty("Level").TryGetInt32(out _) && value.GetProperty("Experience").TryGetInt64(out _) && value.GetProperty("UnspentSkillPoints").TryGetInt32(out _) && value.GetProperty("CharacterClass").TryGetInt32(out _);
    private static bool Quests(JsonElement value) => Array(value, item => HasExactProperties(item, ["QuestId", "Status", "ObjectiveCounts"]) && item.GetProperty("QuestId").ValueKind == JsonValueKind.String && item.GetProperty("Status").TryGetInt32(out _) && Array(item.GetProperty("ObjectiveCounts"), count => count.TryGetInt64(out _)));
    private static bool EnemyKills(JsonElement value) => Array(value, item => HasExactProperties(item, ["EnemyId", "Count"]) && item.GetProperty("EnemyId").ValueKind == JsonValueKind.String && item.GetProperty("Count").TryGetInt64(out _));
    private static bool StringArray(JsonElement value) => Array(value, item => item.ValueKind == JsonValueKind.String);
    private static bool Array(JsonElement value, Func<JsonElement, bool> valid) => value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(valid);
    private static bool HasExactProperties(JsonElement value, string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        JsonProperty[] properties = value.EnumerateObject().ToArray();
        return properties.Length == expected.Length && properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() == expected.Length &&
            properties.Select(property => property.Name).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }
    internal static bool IsAckEligible(ProgressServerEventResponse? response, ProgressServerEventEnvelope request)
    {
        if (response is null || !response.Recorded || response.EventId != request.EventId || response.ProgressRevision < 0 || response.ChangedDomains is null ||
            !KnownOutcome(request.EventKind, response.Outcome)) return false;
        if (request.EventKind == "ZoneVisited")
        {
            if (response.Outcome == "Ok") return response.ChangedDomains.SequenceEqual(["Quest"]) && ValidPlayer(response, request);
            if (response.Outcome == "NoChange") return response.ChangedDomains.Length == 0 && ValidPlayer(response, request);
            return response.Player is null && response.ChangedDomains.Length == 0;
        }
        if (response.Outcome != "Ok") return response.Player is null && response.ChangedDomains.Length == 0;
        string[] domains = response.ChangedDomains;
        return domains.Length > 0 && domains.Distinct(StringComparer.Ordinal).Count() == domains.Length &&
            domains.SequenceEqual(domains.Order(StringComparer.Ordinal)) && domains.Contains("Compendium", StringComparer.Ordinal) &&
            domains.All(domain => domain is "Compendium" or "Inventory" or "Quest" or "Status") && ValidPlayer(response, request);
    }
    private static bool ValidPlayer(ProgressServerEventResponse response, ProgressServerEventEnvelope request) =>
        NormalProgressClient.ValidCanonicalPlayer(response.Player, request.UserId, response.ProgressRevision);
    private static bool KnownOutcome(string kind, string outcome) => kind == "EnemyKilled"
        ? outcome is "Ok" or "UnknownEnemy" or "LimitReached" or "PlacementNotRegistered" or "PlacementMismatch" or "PlacementInactive"
        : kind == "ZoneVisited" && outcome is "Ok" or "NoChange" or "LimitReached" or "PlacementNotRegistered" or "PlacementMismatch" or "PlacementInactive";
    private static ProgressServerEventResponse Fail(string outcome, string eventId) => new() { Outcome = outcome, EventId = eventId, Recorded = false };
    private bool TryReserve()
    {
        while (true)
        {
            int current = Volatile.Read(ref _pending);
            if (current >= _capacity) return false;
            if (Interlocked.CompareExchange(ref _pending, current + 1, current) == current) return true;
        }
    }
    public void Dispose() { _slots.Dispose(); _http.Dispose(); }
}
