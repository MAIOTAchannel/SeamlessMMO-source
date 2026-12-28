using System.Text;
using System.Text.Json;
using Seamless.Progression;

namespace GatewayServer;

internal interface IRemoteFriendTransport
{
    Task<FriendResponse> CommandAsync(FriendCommandRequest request, CancellationToken cancellationToken);
    Task<FriendResponse> OwnSnapshotAsync(FriendReadRequest request, CancellationToken cancellationToken);
}

/// <summary>Bounded canonical HTTP boundary. Retry identity is owned by ProgressServer's operation ledger.</summary>
internal sealed class FriendProgressClient : IRemoteFriendTransport, IDisposable
{
    private const int MaxRequestBytes = 4096;
    private const int MaxResponseBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _slots;
    private readonly int _capacity;
    private int _pending;

    internal FriendProgressClient(Uri endpoint, string secret, HttpMessageHandler? handler = null, int concurrency = 16, int queueCapacity = 32)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != "/")
            throw new ArgumentException("A Progress HTTP origin is required.", nameof(endpoint));
        if (string.IsNullOrWhiteSpace(secret) || concurrency is < 1 or > 256 || queueCapacity is < 0 or > 4096) throw new ArgumentOutOfRangeException(nameof(secret));
        _capacity = checked(concurrency + queueCapacity);
        _slots = new SemaphoreSlim(concurrency, concurrency);
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = endpoint, Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Add("X-Progress-Secret", secret);
    }

    public Task<FriendResponse> CommandAsync(FriendCommandRequest request, CancellationToken cancellationToken)
    {
        if (request is null || !ValidCommand(request)) return Task.FromResult(Fail("InvalidInput", request?.OperationId ?? string.Empty));
        return SendAsync("/api/friends/command", Clone(request), request.OperationId, response => ValidCommandResponse(response, request), cancellationToken);
    }

    public Task<FriendResponse> OwnSnapshotAsync(FriendReadRequest request, CancellationToken cancellationToken)
    {
        if (request is null || !ValidRead(request)) return Task.FromResult(Fail("InvalidInput", string.Empty));
        return SendAsync("/api/friends/read", Clone(request), string.Empty, response => ValidReadResponse(response, request), cancellationToken);
    }

    private async Task<FriendResponse> SendAsync<T>(string path, T request, string operationId, Func<FriendResponse, bool> valid, CancellationToken cancellationToken)
    {
        byte[] payload;
        try { payload = JsonSerializer.SerializeToUtf8Bytes(request, Json); }
        catch (Exception exception) when (exception is JsonException or NotSupportedException) { return Fail("InvalidInput", operationId); }
        if (payload.Length > MaxRequestBytes || cancellationToken.IsCancellationRequested) return Fail(cancellationToken.IsCancellationRequested ? "Canceled" : "InvalidInput", operationId);
        if (Interlocked.Increment(ref _pending) > _capacity) { Interlocked.Decrement(ref _pending); return Fail("Busy", operationId); }
        bool acquired = false;
        try
        {
            acquired = await _slots.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            if (!acquired) return Fail("Busy", operationId);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); deadline.CancelAfter(TimeSpan.FromSeconds(3));
            using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(payload) };
            message.Content.Headers.ContentType = new("application/json");
            using HttpResponseMessage http = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!http.IsSuccessStatusCode || http.Content.Headers.ContentLength > MaxResponseBytes) return Fail("Unavailable", operationId);
            await using Stream body = await http.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream(); byte[] chunk = new byte[8192];
            while (true)
            {
                int count = await body.ReadAsync(chunk, deadline.Token).ConfigureAwait(false);
                if (count == 0) break;
                if (buffer.Length + count > MaxResponseBytes) return Fail("Unavailable", operationId);
                buffer.Write(chunk, 0, count);
            }
            if (JsonSerializer.Deserialize<FriendResponse>(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)), Json) is not FriendResponse response || !valid(response)) return Fail("Unavailable", operationId);
            return Clone(response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return Fail("Canceled", operationId); }
        catch (OperationCanceledException) { return Fail("Unavailable", operationId); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException) { return Fail("Unavailable", operationId); }
        finally { if (acquired) _slots.Release(); Interlocked.Decrement(ref _pending); }
    }

    internal static bool ValidCommand(FriendCommandRequest request) => request.ProtocolVersion == 1 && ValidTuple(request.UserId, request.SessionEpoch, request.AuthSessionId, request.ConsumerEpoch, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken) && CanonicalGuid(request.OperationId) && request.Operation is "Request" or "Accept" or "Reject" or "Cancel" or "Remove" && ValidUser(request.TargetUserId) && request.TargetUserId != request.UserId && (request.Operation == "Request" ? request.ExpectedPairRevision == 0 : request.ExpectedPairRevision > 0);
    internal static bool ValidRead(FriendReadRequest request) => request.ProtocolVersion == 1 && ValidTuple(request.UserId, request.SessionEpoch, request.AuthSessionId, request.ConsumerEpoch, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken);
    internal static bool ValidCommandResponse(FriendResponse? response, FriendCommandRequest request) => Common(response) && response!.OperationId == request.OperationId && (response.Outcome is "Changed" or "InvalidState" or "InvalidTarget" or "NotRequester" or "NotRecipient" or "RevisionMismatch" or "LimitExceeded" ? response.Recorded && (response.Outcome == "Changed" ? ValidPair(response.Pair, request.UserId) : response.Pair is null) && response.Snapshot is null : response.Outcome is "Busy" or "Unavailable" or "ConsumerSuperseded" or "IdempotencyConflict" or "InvalidInput" && !response.Recorded && response.Pair is null && response.Snapshot is null);
    internal static bool ValidReadResponse(FriendResponse? response, FriendReadRequest request)
    {
        if (!Common(response) || response!.Recorded || response.OperationId != string.Empty || response.Pair is not null) return false;
        return response.Outcome == "Ok" ? ValidSnapshot(response.Snapshot, request.UserId) : response.Outcome is "Busy" or "Unavailable" or "ConsumerSuperseded" or "InvalidInput" && response.Snapshot is null;
    }
    internal static bool ValidOwnSnapshot(FriendResponse? response, FriendReadRequest request) => response is not null && response.Outcome == "Ok" && !response.Recorded && response.OperationId == string.Empty && response.Pair is null && ValidSnapshot(response.Snapshot, request.UserId);
    internal static bool ValidSnapshot(FriendSnapshot? snapshot, string owner)
    {
        if (snapshot is null || snapshot.Revision < 0 || snapshot.Friends is null || snapshot.Incoming is null || snapshot.Outgoing is null || snapshot.Friends.Length > 100 || snapshot.Incoming.Length > 100 || snapshot.Outgoing.Length > 100) return false;
        var others = new HashSet<string>(StringComparer.Ordinal);
        return ValidBucket(snapshot.Friends, owner, "Friends", null, false, others) && ValidBucket(snapshot.Incoming, owner, "Pending", null, true, others) && ValidBucket(snapshot.Outgoing, owner, "Pending", owner, false, others);
    }
    private static bool ValidBucket(FriendPairSnapshot[] values, string owner, string state, string? requester, bool requesterMustBeOther, HashSet<string> others)
    {
        foreach (FriendPairSnapshot value in values)
            if (value is null || value.UserId != owner || !ValidUser(value.OtherUserId) || value.OtherUserId == owner || !others.Add(value.OtherUserId) || value.State != state || value.Revision <= 0 || !ValidUser(value.RequesterUserId) || requester is not null && value.RequesterUserId != requester || requester is null && value.RequesterUserId != owner && value.RequesterUserId != value.OtherUserId || requesterMustBeOther && value.RequesterUserId != value.OtherUserId) return false;
        return true;
    }
    private static bool ValidPair(FriendPairSnapshot? pair, string owner) => pair is not null && pair.UserId == owner && ValidUser(pair.OtherUserId) && pair.OtherUserId != owner && pair.State is "Pending" or "Friends" or "" && pair.Revision > 0 && (pair.State == "" ? pair.RequesterUserId == string.Empty : ValidUser(pair.RequesterUserId));
    private static bool Common(FriendResponse? response) => response is not null && response.Outcome is not null && response.OperationId is not null && response.Message is not null && response.Message.Length <= 1024;
    private static bool ValidTuple(string user, long session, string auth, long consumer, string claim, string gateway, long token) => ValidUser(user) && session > 0 && consumer > 0 && token > 0 && CanonicalGuid(auth) && CanonicalGuid(claim) && ValidId(gateway);
    private static bool ValidUser(string? value) => ValidId(value) && value!.Length <= 128;
    private static bool ValidId(string? value) => !string.IsNullOrWhiteSpace(value) && value == value.Trim() && value.Length <= 128 && Encoding.UTF8.GetByteCount(value) <= 512 && !value.Any(char.IsControl);
    private static bool CanonicalGuid(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
    internal static FriendResponse Fail(string outcome, string operationId) => new() { Outcome = outcome, OperationId = operationId };
    internal static FriendCommandRequest Clone(FriendCommandRequest request) => new() { ProtocolVersion = request.ProtocolVersion, UserId = request.UserId, SessionEpoch = request.SessionEpoch, AuthSessionId = request.AuthSessionId, ConsumerEpoch = request.ConsumerEpoch, ConsumerClaimId = request.ConsumerClaimId, GatewayInstanceId = request.GatewayInstanceId, RoutingOwnerFencingToken = request.RoutingOwnerFencingToken, OperationId = request.OperationId, Operation = request.Operation, TargetUserId = request.TargetUserId, ExpectedPairRevision = request.ExpectedPairRevision };
    internal static FriendReadRequest Clone(FriendReadRequest request) => new() { ProtocolVersion = request.ProtocolVersion, UserId = request.UserId, SessionEpoch = request.SessionEpoch, AuthSessionId = request.AuthSessionId, ConsumerEpoch = request.ConsumerEpoch, ConsumerClaimId = request.ConsumerClaimId, GatewayInstanceId = request.GatewayInstanceId, RoutingOwnerFencingToken = request.RoutingOwnerFencingToken };
    internal static FriendResponse Clone(FriendResponse response) => new() { Outcome = response.Outcome, Recorded = response.Recorded, OperationId = response.OperationId, Pair = response.Pair is null ? null : new FriendPairSnapshot { UserId = response.Pair.UserId, OtherUserId = response.Pair.OtherUserId, State = response.Pair.State, RequesterUserId = response.Pair.RequesterUserId, Revision = response.Pair.Revision }, Snapshot = response.Snapshot is null ? null : new FriendSnapshot { Revision = response.Snapshot.Revision, Friends = response.Snapshot.Friends.Select(ClonePair).ToArray(), Incoming = response.Snapshot.Incoming.Select(ClonePair).ToArray(), Outgoing = response.Snapshot.Outgoing.Select(ClonePair).ToArray() }, Message = response.Message };
    private static FriendPairSnapshot ClonePair(FriendPairSnapshot pair) => new() { UserId = pair.UserId, OtherUserId = pair.OtherUserId, State = pair.State, RequesterUserId = pair.RequesterUserId, Revision = pair.Revision };
    public void Dispose() { _http.Dispose(); _slots.Dispose(); }
}
