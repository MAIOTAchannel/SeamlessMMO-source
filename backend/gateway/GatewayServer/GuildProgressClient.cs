using System.Text;
using System.Text.Json;
using Seamless.Progression;
using GuildContractMember = Seamless.Progression.GuildMemberSnapshot;

namespace GatewayServer;

/// <summary>Canonical guild HTTP boundary. It has no retry policy; durable replay belongs to the coordinator.</summary>
internal interface IRemoteGuildTransport
{
    Task<GuildResponse> CreateAsync(GuildCommandRequest request, CancellationToken cancellationToken);
    Task<GuildResponse> AcceptInviteAsync(GuildCommandRequest request, CancellationToken cancellationToken);
    Task<GuildResponse> LeaveAsync(GuildCommandRequest request, CancellationToken cancellationToken);
    Task<GuildResponse> KickAsync(GuildCommandRequest request, CancellationToken cancellationToken);
    Task<GuildResponse> ReplayRecordedAsync(GuildCommandRequest request, CancellationToken cancellationToken);
    Task<GuildResponse> OwnSnapshotAsync(GuildReadRequest request, CancellationToken cancellationToken);
    Task<GuildResponse> InviteEligibilityAsync(GuildReadRequest request, CancellationToken cancellationToken);
}

internal sealed class GuildProgressClient : IRemoteGuildTransport, IDisposable
{
    private const int MaxRequestBytes = 4096;
    private const int MaxResponseBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _slots;
    private readonly int _capacity;
    private readonly TimeSpan _queueTimeout;
    private readonly TimeSpan _requestTimeout;
    private int _pending;

    internal GuildProgressClient(Uri endpoint, string secret, HttpMessageHandler? handler = null, int concurrency = 16, int queueCapacity = 32, TimeSpan? queueTimeout = null, TimeSpan? requestTimeout = null)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != "/")
            throw new ArgumentException("A Progress HTTP origin is required.", nameof(endpoint));
        if (string.IsNullOrWhiteSpace(secret)) throw new ArgumentException("A service secret is required.", nameof(secret));
        if (concurrency is < 1 or > 256 || queueCapacity is < 0 or > 4096) throw new ArgumentOutOfRangeException(nameof(concurrency));
        _queueTimeout = queueTimeout ?? TimeSpan.FromSeconds(1);
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(3);
        if (_queueTimeout <= TimeSpan.Zero || _requestTimeout <= TimeSpan.Zero || _queueTimeout > TimeSpan.FromSeconds(30) || _requestTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        _capacity = checked(concurrency + queueCapacity);
        _slots = new SemaphoreSlim(concurrency, concurrency);
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = endpoint, Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Add("X-Progress-Secret", secret);
    }

    public Task<GuildResponse> CreateAsync(GuildCommandRequest request, CancellationToken cancellationToken) => SendCommandAsync("/api/guild/create", "Create", request, cancellationToken);
    public Task<GuildResponse> AcceptInviteAsync(GuildCommandRequest request, CancellationToken cancellationToken) => SendCommandAsync("/api/guild/accept-invite", "AcceptInvite", request, cancellationToken);
    public Task<GuildResponse> LeaveAsync(GuildCommandRequest request, CancellationToken cancellationToken) => SendCommandAsync("/api/guild/leave", "Leave", request, cancellationToken);
    public Task<GuildResponse> KickAsync(GuildCommandRequest request, CancellationToken cancellationToken) => SendCommandAsync("/api/guild/kick", "Kick", request, cancellationToken);
    public Task<GuildResponse> ReplayRecordedAsync(GuildCommandRequest request, CancellationToken cancellationToken)
    {
        if (request is null) return Task.FromResult(Fail("InvalidInput", string.Empty));
        GuildCommandRequest frozen = Freeze(request);
        if (!ValidCommand(frozen)) return Task.FromResult(Fail("InvalidInput", frozen.OperationId));
        return SendAsync("/api/guild/recorded-command", frozen, frozen.OperationId,
            response => ValidReplayResponse(response, frozen), cancellationToken);
    }

    public Task<GuildResponse> OwnSnapshotAsync(GuildReadRequest request, CancellationToken cancellationToken) => SendReadAsync("/api/guild/own-snapshot", "OwnSnapshot", request, cancellationToken);
    public Task<GuildResponse> InviteEligibilityAsync(GuildReadRequest request, CancellationToken cancellationToken) => SendReadAsync("/api/guild/invite-eligibility", "InviteEligibility", request, cancellationToken);

    private Task<GuildResponse> SendCommandAsync(string path, string operation, GuildCommandRequest request, CancellationToken ct)
    {
        if (request is null) return Task.FromResult(Fail("InvalidInput", string.Empty));
        GuildCommandRequest frozen = Freeze(request);
        if (frozen.Operation != operation || !ValidCommand(frozen)) return Task.FromResult(Fail("InvalidInput", frozen.OperationId));
        return SendAsync(path, frozen, frozen.OperationId, response => ValidCommandResponse(response, frozen), ct);
    }

    private Task<GuildResponse> SendReadAsync(string path, string kind, GuildReadRequest request, CancellationToken ct)
    {
        if (request is null) return Task.FromResult(Fail("InvalidInput", string.Empty));
        GuildReadRequest frozen = Freeze(request);
        if (frozen.ReadKind != kind || !ValidRead(frozen)) return Task.FromResult(Fail("InvalidInput", string.Empty));
        return SendAsync(path, frozen, string.Empty, response => ValidReadResponse(response, frozen), ct);
    }

    private async Task<GuildResponse> SendAsync<TRequest>(string path, TRequest request, string operationId, Func<GuildResponse, bool> valid, CancellationToken ct)
    {
        byte[] payload;
        try { payload = JsonSerializer.SerializeToUtf8Bytes(request, Json); }
        catch (Exception exception) when (exception is JsonException or NotSupportedException) { return Fail("InvalidInput", operationId); }
        if (payload.Length > MaxRequestBytes) return Fail("InvalidInput", operationId);
        if (ct.IsCancellationRequested) return Fail("Canceled", operationId);
        if (Interlocked.Increment(ref _pending) > _capacity) { Interlocked.Decrement(ref _pending); return Fail("Busy", operationId); }
        bool acquired = false;
        try
        {
            acquired = await _slots.WaitAsync(_queueTimeout, ct).ConfigureAwait(false);
            if (!acquired) return Fail("Busy", operationId);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(_requestTimeout);
            using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(payload) };
            message.Content.Headers.ContentType = new("application/json");
            using HttpResponseMessage response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxResponseBytes) return Fail("Unavailable", operationId);
            await using Stream body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream(); byte[] chunk = new byte[8192];
            while (true)
            {
                int count = await body.ReadAsync(chunk, deadline.Token).ConfigureAwait(false);
                if (count == 0) break;
                if (buffer.Length + count > MaxResponseBytes) return Fail("Unavailable", operationId);
                buffer.Write(chunk, 0, count);
            }
            if (!TryDeserializeStrict(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)), out GuildResponse? parsed) || !valid(parsed!))
                return Fail("Unavailable", operationId);
            return Clone(parsed!);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Fail("Unavailable", operationId); }
        catch (OperationCanceledException) { return Fail("Canceled", operationId); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException) { return Fail("Unavailable", operationId); }
        finally { if (acquired) _slots.Release(); Interlocked.Decrement(ref _pending); }
    }

    private static bool TryDeserializeStrict(ReadOnlySpan<byte> bytes, out GuildResponse? response)
    {
        response = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes.ToArray());
            JsonElement root = document.RootElement;
            string[] expected = ["Outcome", "Recorded", "OperationId", "GuildId", "GuildName", "MasterUserId", "Revision", "Members", "Message"];
            if (root.ValueKind != JsonValueKind.Object || !root.EnumerateObject().Select(item => item.Name).OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(expected.OrderBy(name => name, StringComparer.Ordinal), StringComparer.Ordinal)) return false;
            if (root.GetProperty("Outcome").ValueKind != JsonValueKind.String || root.GetProperty("Recorded").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                root.GetProperty("OperationId").ValueKind != JsonValueKind.String || root.GetProperty("GuildId").ValueKind != JsonValueKind.String || root.GetProperty("GuildName").ValueKind != JsonValueKind.String ||
                root.GetProperty("MasterUserId").ValueKind != JsonValueKind.String || !root.GetProperty("Revision").TryGetInt64(out _) || root.GetProperty("Members").ValueKind != JsonValueKind.Array || root.GetProperty("Message").ValueKind != JsonValueKind.String) return false;
            foreach (JsonElement member in root.GetProperty("Members").EnumerateArray())
                if (member.ValueKind != JsonValueKind.Object || !member.EnumerateObject().Select(item => item.Name).OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(["JoinOrder", "UserId"], StringComparer.Ordinal) ||
                    member.GetProperty("UserId").ValueKind != JsonValueKind.String || !member.GetProperty("JoinOrder").TryGetInt64(out _)) return false;
            response = JsonSerializer.Deserialize<GuildResponse>(bytes, Json);
            return response is not null;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    internal static bool ValidCommand(GuildCommandRequest r) => r.ProtocolVersion == 2 && ValidTuple(r.UserId, r.SessionEpoch, r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken) && CanonicalGuid(r.OperationId) && r.Operation is "Create" or "AcceptInvite" or "Leave" or "Kick" &&
        (r.Operation == "Create" ? ValidName(r.Name) && Empty(r.GuildId, r.FromUserId, r.TargetUserId) && r.InviteRevision == 0 :
         r.Operation == "AcceptInvite" ? r.Name == string.Empty && ValidId(r.GuildId) && ValidUser(r.FromUserId) && r.InviteRevision > 0 && r.TargetUserId == string.Empty :
         r.Operation == "Leave" ? r.Name == string.Empty && Empty(r.GuildId, r.FromUserId, r.TargetUserId) && r.InviteRevision == 0 :
         r.Name == string.Empty && Empty(r.GuildId, r.FromUserId) && r.InviteRevision == 0 && ValidUser(r.TargetUserId));
    internal static bool ValidRead(GuildReadRequest r) => r.ProtocolVersion == 2 && ValidTuple(r.UserId, r.SessionEpoch, r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken) && r.ReadKind is "OwnSnapshot" or "InviteEligibility" && (r.ReadKind == "OwnSnapshot" ? r.TargetUserId == string.Empty : ValidUser(r.TargetUserId) && r.TargetUserId != r.UserId);

    internal static bool ValidCommandResponse(GuildResponse? r, GuildCommandRequest request)
    {
        if (!CommonResponseValid(r) || r!.OperationId != request.OperationId) return false;
        if (r.Outcome is "Busy" or "Unavailable" or "ConsumerSuperseded" or "IdempotencyConflict") return EmptyResponse(r);
        if (r.Outcome == "InvalidInput") return EmptyResponse(r);
        bool allowed = request.Operation switch
        {
            "Create" => r.Outcome is "Changed" or "InvalidState" or "NameInvalid" or "LimitExceeded",
            "AcceptInvite" => r.Outcome is "Changed" or "InvalidState" or "InviteExpired" or "GuildFull" or "LimitExceeded",
            "Leave" => r.Outcome is "Changed" or "InvalidState" or "LimitExceeded",
            "Kick" => r.Outcome is "Changed" or "InvalidState" or "InvalidTarget" or "NotMaster" or "LimitExceeded",
            _ => false,
        };
        if (!allowed || !r.Recorded) return false;
        if (r.Outcome != "Changed") return EmptySnapshot(r);
        if (request.Operation == "Leave" && r.Members.Length == 0)
            return ValidId(r.GuildId) && ValidName(r.GuildName) && r.MasterUserId == string.Empty && r.Revision > 0 && r.Message == string.Empty;
        if (!ValidSnapshot(r)) return false;
        return request.Operation switch
        {
            "Create" => r.MasterUserId == request.UserId && r.Revision == 1 && r.Members.Length == 1 && r.Members[0].UserId == request.UserId && r.Members[0].JoinOrder == 1,
            "AcceptInvite" => r.GuildId == request.GuildId && r.Members.Length is >= 2 and <= 50 && r.Members.Any(member => member.UserId == request.UserId),
            "Leave" => r.Members.Length == 0 || !r.Members.Any(member => member.UserId == request.UserId),
            "Kick" => r.MasterUserId == request.UserId && !r.Members.Any(member => member.UserId == request.TargetUserId),
            _ => false,
        };
    }

    internal static bool ValidReplayResponse(GuildResponse? r, GuildCommandRequest request)
    {
        if (!CommonResponseValid(r) || r!.OperationId != request.OperationId) return false;
        if (r.Outcome == "NotRecorded") return !r.Recorded && EmptyResponse(r);
        if (r.Outcome is "Busy" or "Unavailable" or "ConsumerSuperseded" or "IdempotencyConflict" or "InvalidInput")
            return EmptyResponse(r);
        return ValidCommandResponse(r, request);
    }

    internal static bool ValidReadResponse(GuildResponse? r, GuildReadRequest request)
    {
        if (!CommonResponseValid(r) || r!.Recorded || r.OperationId != string.Empty) return false;
        if (r.Outcome is "Busy" or "Unavailable" or "ConsumerSuperseded" or "InvalidInput") return EmptyResponse(r);
        if (request.ReadKind == "OwnSnapshot")
            return r.Outcome == "Ok" ? ValidSnapshot(r) && r.Members.Any(member => member.UserId == request.UserId) : r.Outcome == "InvalidState" && EmptySnapshot(r);
        return r.Outcome == "Changed" ? ValidEligibilitySnapshot(r, request.UserId) : r.Outcome is "InvalidState" or "NotMaster" or "GuildFull" && EmptySnapshot(r);
    }

    private static bool CommonResponseValid(GuildResponse? r) => r is not null && r.Outcome is not null && r.Message is not null && r.Message.Length <= 1024 && r.GuildId is not null && r.GuildName is not null && r.MasterUserId is not null && r.OperationId is not null && r.Members is not null && r.Members.Length <= 50;
    private static bool EmptyResponse(GuildResponse r) => !r.Recorded && EmptySnapshot(r);
    private static bool EmptySnapshot(GuildResponse r) => r.GuildId == string.Empty && r.GuildName == string.Empty && r.MasterUserId == string.Empty && r.Revision == 0 && r.Members.Length == 0;
    private static bool ValidEligibilitySnapshot(GuildResponse r, string user) => r.GuildId.Length > 0 && ValidId(r.GuildId) && ValidName(r.GuildName) && r.MasterUserId == user && r.Revision > 0 && r.Members.Length == 0 && r.Message == string.Empty;
    private static bool ValidSnapshot(GuildResponse r)
    {
        if (!ValidId(r.GuildId) || !ValidName(r.GuildName) || !ValidUser(r.MasterUserId) || r.Revision <= 0 || r.Message != string.Empty || r.Members.Length is < 1 or > 50 || r.Members[0].UserId != r.MasterUserId) return false;
        long previous = 0; var users = new HashSet<string>(StringComparer.Ordinal);
        foreach (GuildContractMember member in r.Members)
        {
            if (member is null || !ValidUser(member.UserId) || !users.Add(member.UserId) || member.JoinOrder <= previous) return false;
            previous = member.JoinOrder;
        }
        return true;
    }
    private static bool ValidTuple(string user, long session, string auth, long consumer, string claim, string gateway, long token) => ValidUser(user) && session > 0 && consumer > 0 && token > 0 && CanonicalGuid(auth) && CanonicalGuid(claim) && ValidId(gateway);
    private static bool ValidUser(string? value) => ValidId(value) && value!.Length <= 128;
    private static bool ValidId(string? value) => !string.IsNullOrWhiteSpace(value) && value == value.Trim() && value.Length <= 128 && Encoding.UTF8.GetByteCount(value) <= 512 && !value.Any(char.IsControl);
    private static bool ValidName(string? value) => !string.IsNullOrWhiteSpace(value) && value == value.Trim() && value.Length <= 24 && Encoding.UTF8.GetByteCount(value) <= 96;
    private static bool CanonicalGuid(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
    private static bool Empty(params string[] values) => values.All(value => value == string.Empty);
    private static GuildCommandRequest Freeze(GuildCommandRequest r) => new() { ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken, OperationId = r.OperationId, Operation = r.Operation, Name = r.Name, GuildId = r.GuildId, FromUserId = r.FromUserId, InviteRevision = r.InviteRevision, TargetUserId = r.TargetUserId };
    private static GuildReadRequest Freeze(GuildReadRequest r) => new() { ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken, ReadKind = r.ReadKind, TargetUserId = r.TargetUserId };
    internal static GuildResponse Clone(GuildResponse r) => new() { Outcome = r.Outcome, Recorded = r.Recorded, OperationId = r.OperationId, GuildId = r.GuildId, GuildName = r.GuildName, MasterUserId = r.MasterUserId, Revision = r.Revision, Members = r.Members.Select(member => new GuildContractMember { UserId = member.UserId, JoinOrder = member.JoinOrder }).ToArray(), Message = r.Message };
    internal static GuildResponse Fail(string outcome, string operationId) => new() { Outcome = outcome, OperationId = operationId };
    public void Dispose() { _http.Dispose(); _slots.Dispose(); }
}
