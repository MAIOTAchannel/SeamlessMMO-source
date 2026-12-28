using System.Text;
using System.Text.Json;

namespace GatewayServer;

/// <summary>Read-only validator for an already acquired Zone outbox lease.</summary>
internal sealed record ZoneOutboxLeaseProof(string HolderId, string RequestId, string ZoneId, long RuntimeGeneration,
    string UserId, long SessionEpoch, string PlacementId, string Mode, long FencingToken, long ExpiresUnixMilliseconds);

internal sealed class ZoneOutboxLeaseValidationClient : IDisposable
{
    internal const int MaxJsonBytes = 4096, MaxResponseBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly HttpClient _http; private readonly SemaphoreSlim _slots; private readonly int _capacity; private int _pending;

    internal ZoneOutboxLeaseValidationClient(Uri origin, string validatorCredential, HttpMessageHandler? handler = null, int concurrency = 16, int queueCapacity = 32)
    {
        if (!origin.IsAbsoluteUri || origin.Scheme is not ("http" or "https") || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 || origin.AbsolutePath != "/" || string.IsNullOrWhiteSpace(validatorCredential) || validatorCredential.Length is < 16 or > 512 || concurrency is < 1 or > 256 || queueCapacity is < 0 or > 4096) throw new ArgumentException("Invalid lease validator configuration.");
        _capacity = checked(concurrency + queueCapacity); _slots = new SemaphoreSlim(concurrency, concurrency);
        _http = handler is null
            ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            : new HttpClient(handler, disposeHandler: false);
        _http.BaseAddress = origin; _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.Add("X-Zone-Outbox-Lease-Validator-Credential", validatorCredential);
    }

    internal async Task<bool> ValidateAsync(ZoneOutboxLeaseProof proof, CancellationToken ct)
    {
        if (!ValidProof(proof) || !TryReserve()) return false;
        bool acquired = false;
        try
        {
            if (!(acquired = await _slots.WaitAsync(TimeSpan.FromSeconds(1), ct))) return false;
            if (!TrySerializeForTransport(proof, out byte[] body)) return false;
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(3));
            using HttpRequestMessage request = new(HttpMethod.Post, "/internal/zone-outbox-leases/validate") { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode != System.Net.HttpStatusCode.OK || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)) return false;
            byte[] reply = await ReadBoundedAsync(response.Content, deadline.Token);
            return TryRead(reply, proof);
        }
        catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException or IOException or JsonException or InvalidDataException) { return false; }
        finally { if (acquired) _slots.Release(); Interlocked.Decrement(ref _pending); }
    }

    internal static bool TrySerializeForTransport(ZoneOutboxLeaseProof proof, out byte[] body)
    {
        if (proof is null) { body = []; return false; }
        body = JsonSerializer.SerializeToUtf8Bytes(new { proof.HolderId, proof.RequestId, proof.ZoneId, proof.RuntimeGeneration, proof.UserId, proof.SessionEpoch, proof.PlacementId, proof.Mode, FencingToken = proof.FencingToken.ToString(System.Globalization.CultureInfo.InvariantCulture), proof.ExpiresUnixMilliseconds }, Json);
        return body.Length <= MaxJsonBytes && ValidProof(proof);
    }
    private static bool ValidProof(ZoneOutboxLeaseProof p) => p is not null && Guid.TryParseExact(p.HolderId, "N", out _) && Guid.TryParseExact(p.RequestId, "N", out _) && Text(p.ZoneId) && Text(p.UserId) && p.RuntimeGeneration is > 0 and <= 9_000_000_000_000L && p.SessionEpoch > 0 && Guid.TryParseExact(p.PlacementId, "D", out _) && p.Mode is "Active" or "Recovery" && p.FencingToken > 0 && p.ExpiresUnixMilliseconds > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static bool Text(string value) { try { return !string.IsNullOrWhiteSpace(value) && StrictUtf8.GetByteCount(value) <= 128; } catch (EncoderFallbackException) { return false; } }
    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken ct) { if (content.Headers.ContentLength is long length && length > MaxResponseBytes) throw new InvalidDataException(); await using Stream input = await content.ReadAsStreamAsync(ct); using MemoryStream output = new(); byte[] buffer = new byte[8192]; while (true) { int read = await input.ReadAsync(buffer, ct); if (read == 0) break; if (output.Length + read > MaxResponseBytes) throw new InvalidDataException(); output.Write(buffer, 0, read); } return output.ToArray(); }
    private static bool TryRead(ReadOnlySpan<byte> bytes, ZoneOutboxLeaseProof proof)
    {
        try { using JsonDocument document = JsonDocument.Parse(bytes.ToArray()); JsonElement root = document.RootElement; JsonProperty[] properties = root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().ToArray() : []; string[] expected = ["Outcome", "FencingToken", "ExpiresUnixMilliseconds"]; if (properties.Length != expected.Length || properties.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != expected.Length || !properties.Select(x => x.Name).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal) || root.GetProperty("Outcome").ValueKind != JsonValueKind.String || root.GetProperty("FencingToken").ValueKind != JsonValueKind.String || !root.GetProperty("ExpiresUnixMilliseconds").TryGetInt64(out long expiry)) return false; return root.GetProperty("Outcome").GetString() == "Valid" && root.GetProperty("FencingToken").GetString() == proof.FencingToken.ToString(System.Globalization.CultureInfo.InvariantCulture) && expiry == proof.ExpiresUnixMilliseconds; }
        catch (JsonException) { return false; } catch (InvalidOperationException) { return false; }
    }
    private bool TryReserve() { while (true) { int current = Volatile.Read(ref _pending); if (current >= _capacity) return false; if (Interlocked.CompareExchange(ref _pending, current + 1, current) == current) return true; } }
    public void Dispose() { _slots.Dispose(); _http.Dispose(); }
}
