using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Seamless.Progression;
using Seamless.ZoneProgress;

namespace GatewayServer;

/// <summary>Bounded service-authenticated transport for the dedicated lifecycle recovery API. It never retries.</summary>
internal sealed class LifecycleRecoveryProgressClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null, PropertyNameCaseInsensitive = false };
    private readonly HttpClient _http;
    private readonly FifoSlotGate _slots;
    private readonly int _capacity;
    private readonly TimeSpan _queueTimeout;
    private readonly TimeSpan _requestTimeout;
    private int _retained;

    internal LifecycleRecoveryProgressClient(Uri endpoint, string secret, HttpMessageHandler? handler = null,
        int concurrency = 16, int queueCapacity = 32, TimeSpan? queueTimeout = null, TimeSpan? requestTimeout = null)
    {
        if (endpoint is null || !endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0 ||
            endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != "/")
            throw new ArgumentException("A Progress HTTP origin is required.", nameof(endpoint));
        if (string.IsNullOrWhiteSpace(secret) || !StrictUtf8AtMost(secret, 4096)) throw new ArgumentException("A bounded service secret is required.", nameof(secret));
        if (concurrency is < 1 or > 256 || queueCapacity is < 0 or > 4096) throw new ArgumentOutOfRangeException(nameof(concurrency));
        _queueTimeout = queueTimeout ?? TimeSpan.FromSeconds(1); _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(3);
        if (_queueTimeout <= TimeSpan.Zero || _requestTimeout <= TimeSpan.Zero || _queueTimeout > TimeSpan.FromSeconds(30) || _requestTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        _capacity = checked(concurrency + queueCapacity); _slots = new FifoSlotGate(concurrency);
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = endpoint, Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Add("X-Progress-Secret", secret);
    }

    internal Task<LifecycleRecoveryResponse> CreateClaimAsync(LifecycleRecoveryCreateClaimRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/claims/create", request, ClaimFailure, (r, q) => ValidCreateResponse(r, q), ct);
    internal Task<LifecycleRecoveryCurrentConsumerLookupResponse> LookupCurrentConsumerAsync(
        LifecycleRecoveryCurrentConsumerLookupRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/claims/current-consumer", request, LookupFailure,
            (r, q) => ValidCurrentConsumerLookupResponse(r, q), ct);
    internal Task<LifecycleRecoveryResponse> CheckpointAsync(LifecycleRecoveryCheckpointRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/claims/checkpoint", request, ClaimFailure, (r, q) => ValidCheckpointResponse(r, q), ct);
    internal Task<LifecycleRecoveryResponse> TakeoverAsync(LifecycleRecoveryTakeoverRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/claims/takeover", request, ClaimFailure, (r, q) => ValidTakeoverResponse(r, q), ct);
    internal Task<LifecycleRecoveryResponse> TerminalCleanupTakeoverAsync(LifecycleRecoveryTerminalTakeoverRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/claims/terminal-cleanup-takeover", request, ClaimFailure, (r, q) => ValidTerminalTakeoverResponse(r, q), ct);
    internal Task<LifecycleRecoveryResponse> CompleteAsync(LifecycleRecoveryCompleteRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/claims/complete", request, ClaimFailure, (r, q) => ValidCompleteResponse(r, q), ct);
    internal Task<LifecycleRecoveryResponse> QueryCompletionAsync(LifecycleRecoveryCompletionQueryRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/completions/query", request, ClaimFailure, (r, q) => ValidCompletionQueryResponse(r, q), ct);

    internal Task<LifecycleRecoveryLifecycleResponse> InspectAsync(LifecycleRecoveryInspectRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/lifecycle/inspect", request, LifecycleFailure, (r, q) => ValidLifecycleResponse(r, q, LifecycleRoute.Inspect), ct);
    internal Task<LifecycleRecoveryLifecycleResponse> AdvanceCloseAsync(LifecycleRecoveryAdvanceCloseRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/lifecycle/advance-close", request, LifecycleFailure, (r, q) => ValidLifecycleResponse(r, q, LifecycleRoute.Close), ct);
    internal Task<LifecycleRecoveryLifecycleResponse> AdvanceSwitchAsync(LifecycleRecoveryAdvanceSwitchRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/lifecycle/advance-switch", request, LifecycleFailure, (r, q) => ValidLifecycleResponse(r, q, LifecycleRoute.Switch), ct);
    internal Task<LifecycleRecoveryLifecycleResponse> PreparedCancelAsync(LifecycleRecoveryPreparedCancelRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/lifecycle/prepared-cancel", request, LifecycleFailure, (r, q) => ValidLifecycleResponse(r, q, LifecycleRoute.CancelPrepared), ct);

    internal Task<LifecycleRecoveryEventResponse> IssueRecoveredEventLeaseAsync(LifecycleRecoveryEventLeaseIssueRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/recovered-events/lease", request, EventFailure, (r, q) => ValidEventResponse(r, q, true), ct);
    internal Task<LifecycleRecoveryEventResponse> SubmitRecoveredEventAsync(LifecycleRecoveryEventSubmitRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/recovered-events/submit", request, EventFailure, (r, q) => ValidEventResponse(r, q, false), ct);
    internal Task<LifecycleRecoveryGatherResponse> IssueRecoveredGatherLeaseAsync(LifecycleRecoveryGatherLeaseIssueRequest request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/recovered-gather/lease", request, GatherFailure, (r, q) => ValidGatherResponse(r, q, true), ct);
    internal Task<LifecycleRecoveryGatherResponse> QueryRecoveredGatherAsync(NormalProgressLifecycleRecoveredGatherQuery request, CancellationToken ct) =>
        Send("/api/progress/lifecycle-recovery/recovered-gather/query", request, GatherFailure, (r, q) => ValidGatherResponse(r, q, false), ct);

    private Task<TResponse> Send<TRequest, TResponse>(string path, TRequest request, Func<string, TResponse> failure,
        Func<TResponse, TRequest, bool> validateResponse, CancellationToken ct) where TRequest : class where TResponse : class
    {
        if (!Plausible(request) || !PreflightRequest(request)) return Task.FromResult(failure("InvalidInput"));
        if (Interlocked.Increment(ref _retained) > _capacity) { Interlocked.Decrement(ref _retained); return Task.FromResult(failure("Busy")); }
        byte[] payload; TRequest frozen;
        try
        {
            if (!WellFormedStrings(request)) return Release(failure("InvalidInput"));
            payload = JsonSerializer.SerializeToUtf8Bytes(request, Json);
            if (payload.Length is < 2 || payload.Length > LifecycleRecoveryRequestLimits.MaxRequestBytes) return Release(failure("InvalidInput"));
            frozen = JsonSerializer.Deserialize<TRequest>(payload, Json)!;
            if (frozen is null || !ValidRequest(frozen)) return Release(failure("InvalidInput"));
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or OverflowException)
        { return Release(failure("InvalidInput")); }
        return SendRetainedAsync(path, payload, frozen, failure, validateResponse, ct);

        Task<TResponse> Release(TResponse response) { Interlocked.Decrement(ref _retained); return Task.FromResult(response); }
    }

    private async Task<TResponse> SendRetainedAsync<TRequest, TResponse>(string path, byte[] payload, TRequest frozen,
        Func<string, TResponse> failure, Func<TResponse, TRequest, bool> validateResponse, CancellationToken ct)
        where TRequest : class where TResponse : class
    {
        bool acquired = false;
        try
        {
            acquired = await _slots.WaitAsync(_queueTimeout, ct); if (!acquired) return failure("Busy");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(_requestTimeout);
            using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(payload) };
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using HttpResponseMessage response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > LifecycleRecoveryRequestLimits.MaxResponseBytes ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)) return failure("Unavailable");
            await using Stream body = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream(); byte[] chunk = new byte[4096];
            while (true)
            {
                int count = await body.ReadAsync(chunk, deadline.Token); if (count == 0) break;
                if (buffer.Length + count > LifecycleRecoveryRequestLimits.MaxResponseBytes) return failure("Unavailable");
                buffer.Write(chunk, 0, count);
            }
            byte[] bytes = buffer.ToArray();
            if (!ExactJson<TResponse>(bytes)) return failure("Unavailable");
            TResponse? result = JsonSerializer.Deserialize<TResponse>(bytes, Json);
            return result is not null && validateResponse(result, frozen) ? result : failure("Unavailable");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return failure("Unavailable"); }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or ObjectDisposedException) { return failure("Unavailable"); }
        finally { if (acquired) _slots.Release(); Interlocked.Decrement(ref _retained); }
    }

    private static bool Plausible(object? request) => request switch
    {
        LifecycleRecoveryCreateClaimRequest r => r.AuthorityRecord is { Length: > 0 } && r.AuthorityRecord.Length <= ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes,
        LifecycleRecoveryCurrentConsumerLookupRequest r => RecordSize(r.AuthorityRecord),
        LifecycleRecoveryCheckpointRequest r => RecordSize(r.OldAuthorityRecord) && RecordSize(r.NewAuthorityRecord),
        LifecycleRecoveryTakeoverRequest r => RecordSize(r.OldAuthorityRecord) && RecordSize(r.NewAuthorityRecord),
        LifecycleRecoveryTerminalTakeoverRequest r => RecordSize(r.ConfirmedAuthorityRecord),
        LifecycleRecoveryCompleteRequest r => RecordSize(r.ConfirmedAuthorityRecord),
        LifecycleRecoveryCompletionQueryRequest => true,
        LifecycleRecoveryEventLeaseIssueRequest r => RecordSize(r.CurrentAuthorityRecord) && SavedSize(r.SavedEventBytes),
        LifecycleRecoveryEventSubmitRequest r => RecordSize(r.CurrentAuthorityRecord) && SavedSize(r.SavedEventBytes),
        LifecycleRecoveryLifecycleRequest r => RecordSize(r.CurrentAuthorityRecord),
        _ => false,
    };
    private static bool RecordSize(byte[]? value) => value is { Length: > 0 } && value.Length <= ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes;
    private static bool SavedSize(byte[]? value) => value is { Length: > 0 } && value.Length <= ZoneProgressEventSavedBytesCodec.MaxSavedBytes;
    private static bool PreflightRequest(object request) => request switch
    {
        LifecycleRecoveryCreateClaimRequest r => BoundedUser(r.UserId) && BoundedAuthorityKey(r.OriginalAuthorityKey) && PreflightConsumer(r.CurrentOrdinaryConsumerExpected) && PreflightCurrent(r.CurrentRecoveryAuthority),
        LifecycleRecoveryCurrentConsumerLookupRequest r => BoundedUser(r.UserId) && BoundedGuid(r.RecoveryId) &&
            BoundedAuthorityKey(r.OriginalAuthorityKey) && PreflightCurrent(r.CurrentRecoveryAuthority),
        LifecycleRecoveryCheckpointRequest r => PreflightClaim(r.ExpectedClaim) && PreflightCurrent(r.CurrentRecoveryAuthority),
        LifecycleRecoveryTakeoverRequest r => BoundedUser(r.UserId) && BoundedGuid(r.RecoveryId) && BoundedAuthorityKey(r.OriginalAuthorityKey) && PreflightCurrent(r.NewRecoveryAuthority),
        LifecycleRecoveryTerminalTakeoverRequest r => BoundedUser(r.UserId) && BoundedGuid(r.RecoveryId) && BoundedAuthorityKey(r.OriginalAuthorityKey) && PreflightCurrent(r.NewRecoveryAuthority),
        LifecycleRecoveryCompleteRequest r => PreflightClaim(r.ExpectedClaim) && PreflightCurrent(r.CurrentRecoveryAuthority),
        LifecycleRecoveryCompletionQueryRequest r => BoundedUser(r.UserId) && BoundedGuid(r.RecoveryId) && BoundedAuthorityKey(r.OriginalAuthorityKey) && BoundedHash(r.OriginalAuthoritySha256) && BoundedHash(r.ConfirmedSha256),
        LifecycleRecoveryEventLeaseIssueRequest r => PreflightLifecycle(r) && PreflightTransport(r.CurrentTransport),
        LifecycleRecoveryEventSubmitRequest r => PreflightLifecycle(r) && PreflightTransport(r.CurrentTransport) && PreflightEventLease(r.Lease),
        LifecycleRecoveryGatherLeaseIssueRequest r => PreflightLifecycle(r) && PreflightTransport(r.CurrentTransport),
        NormalProgressLifecycleRecoveredGatherQuery r => PreflightLifecycle(r) && PreflightTransport(r.CurrentTransport) && PreflightGatherLease(r.Lease),
        LifecycleRecoveryLifecycleRequest r => PreflightLifecycle(r),
        _ => false,
    };
    private static bool PreflightConsumer(LifecycleRecoveryConsumerTuple? r) => r is not null && BoundedGuid(r.AuthSessionId) && BoundedGuid(r.ConsumerClaimId) && BoundedGateway(r.GatewayInstanceId);
    private static bool PreflightCurrent(LifecycleRecoveryCurrentAuthority? r) => r is not null && BoundedGateway(r.GatewayInstanceId);
    private static bool PreflightClaim(LifecycleRecoveryClaimLease? r) => r is not null && BoundedUser(r.UserId) && BoundedGuid(r.RecoveryId) && BoundedAuthorityKey(r.OriginalAuthorityKey) &&
        BoundedHash(r.OriginalAuthoritySha256) && BoundedGateway(r.GatewayInstanceId) && BoundedHash(r.SidecarSha256) &&
        BoundedEnum<ZoneLifecycleAuthorityPhase>(r.MainPhase) && BoundedEnum<ZoneLifecyclePermitPhase>(r.PermitPhase) &&
        BoundedEnum<ZoneLifecycleAuthorityRole>(r.RecoveryRole) && BoundedEnum<ZoneLifecycleOperationIntent>(r.OperationIntent) &&
        BoundedEnum<ZoneLifecycleRecoveryAction>(r.RecoveryAction) && BoundedOptionalGuid(r.CorrelationId) && BoundedAuthority(r.Authority);
    private static bool PreflightLifecycle(LifecycleRecoveryLifecycleRequest? r) => r is not null && PreflightClaim(r.ExpectedClaim) && PreflightCurrent(r.CurrentRecoveryAuthority);
    private static bool PreflightTransport(LifecycleRecoveryTransportEvidence? r) => r is not null && BoundedGateway(r.GatewayInstanceId) && BoundedGuid(r.ZoneRegistrationReference) &&
        BoundedText(r.ZoneId, 128, 128) && BoundedText(r.ZoneName, 128, 128) && BoundedGuidN(r.RecoveryLeaseHolderId) &&
        BoundedGuidN(r.RecoveryLeaseRequestId) && BoundedText(r.RecoveryLeaseZoneId, 128, 128) && BoundedUser(r.RecoveryLeaseUserId) &&
        BoundedGuid(r.RecoveryLeasePlacementId) && BoundedExact(r.RecoveryLeaseMode, 8);
    private static bool PreflightEventLease(RecoveredZoneEventIngressLease? r) => r is not null && BoundedUser(r.UserId) && BoundedGuid(r.RecoveryId) &&
        BoundedHash(r.OriginalAuthoritySha256) && BoundedHash(r.SidecarSha256) && BoundedGuid(r.OriginalPlacementId) &&
        BoundedText(r.OriginalZoneId, 128, 128) && BoundedText(r.OriginalZoneName, 128, 128) && BoundedGuid(r.EventId) &&
        BoundedText(r.EventKind, 128, 128) && BoundedOptionalGuid(r.TransferId) && BoundedHash(r.SavedBytesSha256) &&
        PreflightTransport(r.CurrentTransport) && BoundedAuthority(r.Authority);
    private static bool PreflightGatherLease(RecoveredGatherLifecycleLease? r) => r is not null && BoundedUser(r.UserId) && BoundedGuid(r.RecoveryId) &&
        BoundedHash(r.OriginalAuthoritySha256) && BoundedHash(r.SidecarSha256) && BoundedGuid(r.PermitId) && BoundedHash(r.CommandInputHash) &&
        PreflightTransport(r.CurrentTransport) && BoundedAuthority(r.Authority);
    private static bool BoundedUser(string? value) => BoundedText(value, 128, 512);
    private static bool BoundedGateway(string? value) => BoundedText(value, 128, 512);
    private static bool BoundedAuthorityKey(string? value) => BoundedText(value, 256, 1024);
    private static bool BoundedGuid(string? value) => BoundedExact(value, 36);
    private static bool BoundedGuidN(string? value) => BoundedExact(value, 32);
    private static bool BoundedOptionalGuid(string? value) => value is not null && (value.Length == 0 || BoundedGuid(value));
    private static bool BoundedHash(string? value) => BoundedExact(value, 64);
    private static bool BoundedAuthority(string? value) => BoundedExact(value, 43);
    private static bool BoundedEnum<T>(string? value) where T : struct, Enum => value is not null && value.Length <= EnumBound<T>.MaximumNameLength;
    private static bool BoundedExact(string? value, int characters) => value is not null && value.Length <= characters;
    private static bool BoundedText(string? value, int characters, int bytes) => value is not null && value.Length <= characters && StrictUtf8AtMost(value, bytes);
    private static class EnumBound<T> where T : struct, Enum
    {
        internal static readonly int MaximumNameLength = Enum.GetNames<T>().Max(static name => name.Length);
    }
    private static bool WellFormedStrings(object value)
    {
        foreach (System.Reflection.PropertyInfo property in value.GetType().GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public))
        {
            object? nested = property.GetValue(value);
            if (nested is string text)
            {
                for (int i = 0; i < text.Length; i++)
                {
                    if (!char.IsSurrogate(text[i])) continue;
                    if (!char.IsHighSurrogate(text[i]) || i + 1 >= text.Length || !char.IsLowSurrogate(text[++i])) return false;
                }
            }
            else if (nested is not null && nested is not byte[] && !property.PropertyType.IsValueType && !WellFormedStrings(nested)) return false;
        }
        return true;
    }

    private static bool ValidRequest(object request) => request switch
    {
        LifecycleRecoveryCreateClaimRequest r => r.ProtocolVersion == 2 && User(r.UserId) && AuthorityKey(r.OriginalAuthorityKey) && CanonicalRecord(r.AuthorityRecord) && CreateRecord(r) && Consumer(r.CurrentOrdinaryConsumerExpected) && Current(r.CurrentRecoveryAuthority),
        LifecycleRecoveryCurrentConsumerLookupRequest r => r.ProtocolVersion == 2 && User(r.UserId) &&
            GuidValue(r.RecoveryId) && AuthorityKey(r.OriginalAuthorityKey) && CanonicalRecord(r.AuthorityRecord) &&
            LocatorRecord(r.UserId, r.RecoveryId, r.OriginalAuthorityKey, r.AuthorityRecord) && Current(r.CurrentRecoveryAuthority),
        LifecycleRecoveryCheckpointRequest r => r.ProtocolVersion == 2 && Claim(r.ExpectedClaim) && CanonicalRecord(r.OldAuthorityRecord) && CanonicalRecord(r.NewAuthorityRecord) && CurrentMatches(r.CurrentRecoveryAuthority, r.ExpectedClaim) && Record(r.ExpectedClaim, r.OldAuthorityRecord) && LocatorRecord(r.ExpectedClaim.UserId, r.ExpectedClaim.RecoveryId, r.ExpectedClaim.OriginalAuthorityKey, r.NewAuthorityRecord),
        LifecycleRecoveryTakeoverRequest r => r.ProtocolVersion == 2 && User(r.UserId) && GuidValue(r.RecoveryId) && AuthorityKey(r.OriginalAuthorityKey) && CanonicalRecord(r.OldAuthorityRecord) && CanonicalRecord(r.NewAuthorityRecord) && LocatorRecord(r.UserId, r.RecoveryId, r.OriginalAuthorityKey, r.OldAuthorityRecord) && LocatorRecord(r.UserId, r.RecoveryId, r.OriginalAuthorityKey, r.NewAuthorityRecord) && Current(r.NewRecoveryAuthority),
        LifecycleRecoveryTerminalTakeoverRequest r => r.ProtocolVersion == 2 && User(r.UserId) && GuidValue(r.RecoveryId) && AuthorityKey(r.OriginalAuthorityKey) && CanonicalRecord(r.ConfirmedAuthorityRecord) && LocatorRecord(r.UserId, r.RecoveryId, r.OriginalAuthorityKey, r.ConfirmedAuthorityRecord, ZoneLifecycleAuthorityPhase.Confirmed) && Current(r.NewRecoveryAuthority),
        LifecycleRecoveryCompleteRequest r => r.ProtocolVersion == 2 && Claim(r.ExpectedClaim) && CanonicalRecord(r.ConfirmedAuthorityRecord) && Record(r.ExpectedClaim, r.ConfirmedAuthorityRecord) && RecordPhase(r.ConfirmedAuthorityRecord, ZoneLifecycleAuthorityPhase.Confirmed) && CurrentMatches(r.CurrentRecoveryAuthority, r.ExpectedClaim) && r.NoUnresolvedZoneObligationValidated,
        LifecycleRecoveryCompletionQueryRequest r => r.ProtocolVersion == 2 && User(r.UserId) && GuidValue(r.RecoveryId) && AuthorityKey(r.OriginalAuthorityKey) && Hash(r.OriginalAuthoritySha256) && r.ConfirmedGeneration > 0 && Hash(r.ConfirmedSha256),
        LifecycleRecoveryEventLeaseIssueRequest r => Lifecycle(r) && TransportMatches(r) && CanonicalSaved(r.SavedEventBytes),
        LifecycleRecoveryEventSubmitRequest r => Lifecycle(r) && TransportMatches(r) && EventLease(r.Lease) && CanonicalSaved(r.SavedEventBytes) && EventLeaseBound(r),
        LifecycleRecoveryGatherLeaseIssueRequest r => Lifecycle(r) && TransportMatches(r),
        NormalProgressLifecycleRecoveredGatherQuery r => Lifecycle(r) && TransportMatches(r) && GatherLease(r.Lease) && GatherLeaseBound(r),
        LifecycleRecoveryInspectRequest r => Lifecycle(r),
        LifecycleRecoveryAdvanceCloseRequest r => Lifecycle(r) && AdvanceRecord(r.CurrentAuthorityRecord, ZoneLifecycleOperationIntent.Close),
        LifecycleRecoveryAdvanceSwitchRequest r => Lifecycle(r) && AdvanceRecord(r.CurrentAuthorityRecord, ZoneLifecycleOperationIntent.Switch),
        LifecycleRecoveryPreparedCancelRequest r => Lifecycle(r) && AdvanceRecord(r.CurrentAuthorityRecord, ZoneLifecycleOperationIntent.CancelPrepared),
        _ => false,
    };
    private static bool Lifecycle(LifecycleRecoveryLifecycleRequest r) => r.ProtocolVersion == 2 && Claim(r.ExpectedClaim) && CanonicalRecord(r.CurrentAuthorityRecord) && CurrentMatches(r.CurrentRecoveryAuthority, r.ExpectedClaim) && Record(r.ExpectedClaim, r.CurrentAuthorityRecord);
    private static bool TransportMatches(LifecycleRecoveryLifecycleRequest request)
    {
        LifecycleRecoveryTransportEvidence transport = request switch
        {
            LifecycleRecoveryEventLeaseIssueRequest r => r.CurrentTransport,
            LifecycleRecoveryEventSubmitRequest r => r.CurrentTransport,
            LifecycleRecoveryGatherLeaseIssueRequest r => r.CurrentTransport,
            NormalProgressLifecycleRecoveredGatherQuery r => r.CurrentTransport,
            _ => new(),
        };
        return Transport(transport) && ZoneLifecycleAuthorityCodec.TryDecode(request.CurrentAuthorityRecord, out ZoneLifecycleAuthorityRecord record) &&
            transport.GatewayInstanceId == request.CurrentRecoveryAuthority.GatewayInstanceId &&
            transport.RoutingOwnerFencingToken == request.CurrentRecoveryAuthority.RoutingOwnerFencingToken &&
            transport.ZoneId == record.OriginalC2.ZoneId && transport.ZoneName == record.OriginalC2.ZoneName &&
            transport.RecoveryLeaseZoneId == record.OriginalC2.ZoneId &&
            transport.RecoveryLeaseRuntimeGeneration == record.Outbox.Identity.ZoneGeneration &&
            transport.RecoveryLeaseRuntimeGeneration < transport.ZoneGeneration &&
            transport.RecoveryLeaseUserId == record.OriginalC2.UserId &&
            transport.RecoveryLeaseSessionEpoch == record.OriginalC2.SessionEpoch &&
            transport.RecoveryLeasePlacementId == record.OriginalC2.PlacementId &&
            transport.RecoveryLeaseExpiresUnixMilliseconds > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }
    private static bool CanonicalRecord(byte[]? bytes) => bytes is not null && ZoneLifecycleAuthorityCodec.TryDecode(bytes, out ZoneLifecycleAuthorityRecord value) && bytes.AsSpan().SequenceEqual(ZoneLifecycleAuthorityCodec.Encode(value));
    private static bool CreateRecord(LifecycleRecoveryCreateClaimRequest request) =>
        ZoneLifecycleAuthorityCodec.TryDecode(request.AuthorityRecord, out ZoneLifecycleAuthorityRecord record) &&
        record.OriginalC2.UserId == request.UserId && GuidValue(record.Correlations.RecoveryId) &&
        LifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2) == request.OriginalAuthorityKey;
    private static bool LocatorRecord(string user, string recoveryId, string authorityKey, byte[] bytes,
        ZoneLifecycleAuthorityPhase? phase = null) =>
        ZoneLifecycleAuthorityCodec.TryDecode(bytes, out ZoneLifecycleAuthorityRecord record) &&
        record.OriginalC2.UserId == user && record.Correlations.RecoveryId == recoveryId &&
        LifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2) == authorityKey &&
        (!phase.HasValue || record.Phase == phase.Value);
    private static bool RecordPhase(byte[] bytes, ZoneLifecycleAuthorityPhase phase) =>
        ZoneLifecycleAuthorityCodec.TryDecode(bytes, out ZoneLifecycleAuthorityRecord record) && record.Phase == phase;
    private static bool CanonicalSaved(byte[]? bytes) => bytes is not null && ZoneProgressEventSavedBytesCodec.TryDecode(bytes, out _);
    private static bool AdvanceRecord(byte[] bytes, ZoneLifecycleOperationIntent intent) =>
        ZoneLifecycleAuthorityCodec.TryDecode(bytes, out ZoneLifecycleAuthorityRecord record) && record.Role == ZoneLifecycleAuthorityRole.Main &&
        record.Phase == ZoneLifecycleAuthorityPhase.LifecycleIntent && record.OperationIntent == intent &&
        (intent == ZoneLifecycleOperationIntent.CancelPrepared
            ? record.RecoveryAction == ZoneLifecycleRecoveryAction.CancelPrepared && record.Outbox.SealState == ZoneLifecycleOutboxSealState.NeverOpened
            : record.Outbox.SealState == ZoneLifecycleOutboxSealState.Sealed && record.Correlations.RetirementId.Length != 0) &&
        (intent != ZoneLifecycleOperationIntent.Switch || record.Handoff is not null);
    private static bool Consumer(LifecycleRecoveryConsumerTuple? r) => r is not null && r.SessionEpoch > 0 && GuidValue(r.AuthSessionId) && r.ConsumerEpoch > 0 && GuidValue(r.ConsumerClaimId) && Gateway(r.GatewayInstanceId) && r.RoutingOwnerFencingToken > 0;
    private static bool Current(LifecycleRecoveryCurrentAuthority? r) => r is not null && Gateway(r.GatewayInstanceId) && r.RoutingOwnerFencingToken > 0 && r.ZoneRegistrationValidated && r.RecoveryLeaseValidated && r.RedisOwnershipValidated;
    private static bool CurrentMatches(LifecycleRecoveryCurrentAuthority? r, LifecycleRecoveryClaimLease? c) => Current(r) && c is not null && r!.GatewayInstanceId == c.GatewayInstanceId && r.RoutingOwnerFencingToken == c.RoutingOwnerFencingToken;
    private static bool Claim(LifecycleRecoveryClaimLease? r) => r is not null && User(r.UserId) && GuidValue(r.RecoveryId) && AuthorityKey(r.OriginalAuthorityKey) && Hash(r.OriginalAuthoritySha256) && Gateway(r.GatewayInstanceId) && r.RoutingOwnerFencingToken > 0 && r.RecoveryEpoch > 0 && r.ClaimVersion > 0 && r.SidecarGeneration > 0 && Hash(r.SidecarSha256) && EnumExact<ZoneLifecycleAuthorityPhase>(r.MainPhase) && EnumExact<ZoneLifecyclePermitPhase>(r.PermitPhase) && EnumExact<ZoneLifecycleAuthorityRole>(r.RecoveryRole) && EnumExact<ZoneLifecycleOperationIntent>(r.OperationIntent) && EnumExact<ZoneLifecycleRecoveryAction>(r.RecoveryAction) && r.CorrelationId is not null && (r.CorrelationId.Length == 0 || GuidValue(r.CorrelationId)) && Authority(r.Authority);
    private static bool Transport(LifecycleRecoveryTransportEvidence? r) => r is not null && Gateway(r.GatewayInstanceId) && r.RoutingOwnerFencingToken > 0 && GuidValue(r.ZoneRegistrationReference) && r.ZoneConnectionAttempt > 0 && Text(r.ZoneId, 128) && Text(r.ZoneName, 128) && r.ZoneGeneration > 0 && r.GatewayHostGeneration > 0 && GuidN(r.RecoveryLeaseHolderId) && GuidN(r.RecoveryLeaseRequestId) && Text(r.RecoveryLeaseZoneId, 128) && r.RecoveryLeaseRuntimeGeneration > 0 && User(r.RecoveryLeaseUserId) && r.RecoveryLeaseSessionEpoch > 0 && GuidValue(r.RecoveryLeasePlacementId) && r.RecoveryLeaseMode == "Recovery" && r.RecoveryLeaseFencingToken > 0 && r.RecoveryLeaseExpiresUnixMilliseconds > 0 && r.CurrentPeerValidated && r.CurrentZoneRegistrationValidated && r.CurrentRecoveryLeaseValidated;
    private static bool EventLease(RecoveredZoneEventIngressLease? r) => r is not null && User(r.UserId) && GuidValue(r.RecoveryId) && Hash(r.OriginalAuthoritySha256) && r.ClaimVersion > 0 && r.SidecarGeneration > 0 && Hash(r.SidecarSha256) && GuidValue(r.OriginalPlacementId) && Text(r.OriginalZoneId, 128) && Text(r.OriginalZoneName, 128) && r.OriginalZoneGeneration > 0 && r.OriginalSessionEpoch > 0 && r.MinimumEventSequence > 0 && r.MaximumEventSequence >= r.MinimumEventSequence && GuidValue(r.EventId) && r.EventSequence >= r.MinimumEventSequence && r.EventSequence <= r.MaximumEventSequence && Token(r.EventKind, 128) && r.TransferId is not null && (r.TransferId.Length == 0 || GuidValue(r.TransferId)) && Hash(r.SavedBytesSha256) && Transport(r.CurrentTransport) && Authority(r.Authority);
    private static bool GatherLease(RecoveredGatherLifecycleLease? r) => r is not null && User(r.UserId) && GuidValue(r.RecoveryId) && Hash(r.OriginalAuthoritySha256) && r.ClaimVersion > 0 && r.SidecarGeneration > 0 && Hash(r.SidecarSha256) && GuidValue(r.PermitId) && r.CommandEpoch > 0 && r.Sequence > 0 && UpperHash(r.CommandInputHash) && r.FrozenRequestByteCount > 0 && Transport(r.CurrentTransport) && Authority(r.Authority);
    private static bool EventLeaseBound(LifecycleRecoveryEventSubmitRequest r) =>
        ZoneProgressEventSavedBytesCodec.TryDecode(r.SavedEventBytes, out ProgressServerEventEnvelope e) &&
        EventLeaseMatchesRequest(r.Lease, r, e, Sha(r.SavedEventBytes));
    private static bool GatherLeaseBound(NormalProgressLifecycleRecoveredGatherQuery r) =>
        ZoneLifecycleAuthorityCodec.TryDecode(r.CurrentAuthorityRecord, out ZoneLifecycleAuthorityRecord record) && record.LatestPermit is not null &&
        GatherLeaseMatchesRequest(r.Lease, r, record, record.LatestPermit);

    private static bool ValidCreateResponse(LifecycleRecoveryResponse r, LifecycleRecoveryCreateClaimRequest q) =>
        ValidClaimShape(r) && (r.Outcome == "Ok"
            ? r.Claim!.UserId == q.UserId && r.Claim.OriginalAuthorityKey == q.OriginalAuthorityKey &&
                r.Claim.RecoveryEpoch == 1 && r.Claim.ClaimVersion == 1 && Owner(r.Claim, q.CurrentRecoveryAuthority) && Record(r.Claim, q.AuthorityRecord)
            : ClaimFailureShape(r) && r.Outcome is "InvalidInput" or "Busy" or "Unavailable" or "RecoveryConflict" or "RecoveryAlreadyCompleted" or "ConsumerSuperseded" or "LineageMismatch");
    private static bool ValidCurrentConsumerLookupResponse(LifecycleRecoveryCurrentConsumerLookupResponse r,
        LifecycleRecoveryCurrentConsumerLookupRequest q)
    {
        if (r.Outcome == "Ok")
            return r.UserId == q.UserId && r.RecoveryId == q.RecoveryId &&
                r.OriginalAuthorityKey == q.OriginalAuthorityKey &&
                ZoneLifecycleAuthorityCodec.TryDecode(q.AuthorityRecord, out ZoneLifecycleAuthorityRecord record) &&
                r.SidecarGeneration == record.Generation && r.SidecarSha256 == Sha(q.AuthorityRecord) &&
                Consumer(r.CurrentOrdinaryConsumer) &&
                CurrentConsumerDescendsFromOriginal(r.CurrentOrdinaryConsumer!, record.OriginalC2) &&
                RecoveryOwnerCanAcquire(r.CurrentOrdinaryConsumer!, q.CurrentRecoveryAuthority);
        return (r.Outcome is "InvalidInput" or "Busy" or "Unavailable" or "ClaimExists" or
            "RecoveryAlreadyCompleted" or "RecoveryConflict" or "ConsumerSuperseded" or "LineageMismatch") &&
            EmptyCurrentConsumerLookup(r);
    }
    private static bool EmptyCurrentConsumerLookup(LifecycleRecoveryCurrentConsumerLookupResponse r) =>
        string.IsNullOrEmpty(r.UserId) && string.IsNullOrEmpty(r.RecoveryId) && string.IsNullOrEmpty(r.OriginalAuthorityKey) &&
        r.SidecarGeneration == 0 && string.IsNullOrEmpty(r.SidecarSha256) && r.CurrentOrdinaryConsumer is null;
    private static bool CurrentConsumerDescendsFromOriginal(LifecycleRecoveryConsumerTuple current, ZoneLifecycleFullC2 original) =>
        current.AuthSessionId == original.AuthSessionId && current.SessionEpoch == original.SessionEpoch &&
        (current.ConsumerEpoch > original.ConsumerEpoch || current.ConsumerEpoch == original.ConsumerEpoch &&
         current.ConsumerClaimId == original.ConsumerClaimId && current.GatewayInstanceId == original.GatewayInstanceId &&
         current.RoutingOwnerFencingToken == original.RoutingOwnerFencingToken);
    private static bool RecoveryOwnerCanAcquire(LifecycleRecoveryConsumerTuple consumer, LifecycleRecoveryCurrentAuthority owner) =>
        owner.RoutingOwnerFencingToken > consumer.RoutingOwnerFencingToken ||
        owner.RoutingOwnerFencingToken == consumer.RoutingOwnerFencingToken &&
        owner.GatewayInstanceId == consumer.GatewayInstanceId;
    private static bool ValidCheckpointResponse(LifecycleRecoveryResponse r, LifecycleRecoveryCheckpointRequest q) =>
        ValidClaimShape(r) && (r.Outcome == "Ok"
            ? SameClaimIdentity(r.Claim!, q.ExpectedClaim) && Owner(r.Claim!, q.CurrentRecoveryAuthority) &&
                q.ExpectedClaim.ClaimVersion < long.MaxValue && r.Claim!.ClaimVersion == q.ExpectedClaim.ClaimVersion + 1 && Record(r.Claim, q.NewAuthorityRecord)
            : ClaimFailureShape(r) && r.Outcome is "InvalidInput" or "InvalidTransition" or "Busy" or "Unavailable" or "RecoveryNotFound" or "InvalidAuthority" or "StaleClaim" or "TerminalOnly" or "LimitExceeded");
    private static bool ValidTakeoverResponse(LifecycleRecoveryResponse r, LifecycleRecoveryTakeoverRequest q) =>
        ValidClaimShape(r) && (r.Outcome == "Ok"
            ? r.Claim!.UserId == q.UserId && r.Claim.RecoveryId == q.RecoveryId && r.Claim.OriginalAuthorityKey == q.OriginalAuthorityKey && Owner(r.Claim, q.NewRecoveryAuthority) && Record(r.Claim, q.NewAuthorityRecord)
            : ClaimFailureShape(r) && r.Outcome is "InvalidInput" or "InvalidTransition" or "Busy" or "Unavailable" or "RecoveryNotFound" or "RecoveryConflict" or "TerminalOnly" or "StaleClaim" or "OwnerNotNewer" or "LimitExceeded");
    private static bool ValidTerminalTakeoverResponse(LifecycleRecoveryResponse r, LifecycleRecoveryTerminalTakeoverRequest q) =>
        ValidClaimShape(r) && (r.Outcome == "Ok"
            ? r.Claim!.UserId == q.UserId && r.Claim.RecoveryId == q.RecoveryId && r.Claim.OriginalAuthorityKey == q.OriginalAuthorityKey && Owner(r.Claim, q.NewRecoveryAuthority) && Record(r.Claim, q.ConfirmedAuthorityRecord)
            : ClaimFailureShape(r) && r.Outcome is "InvalidInput" or "Busy" or "Unavailable" or "RecoveryNotFound" or "RecoveryConflict" or "StaleClaim" or "OwnerNotNewer" or "LimitExceeded");
    private static bool ValidCompleteResponse(LifecycleRecoveryResponse r, LifecycleRecoveryCompleteRequest q) =>
        ValidClaimShape(r) && (r.Outcome == "Completed"
            ? CompletionMatches(r.Completion!, q.ExpectedClaim.UserId, q.ExpectedClaim.RecoveryId, q.ExpectedClaim.OriginalAuthorityKey, q.ExpectedClaim.OriginalAuthoritySha256, q.ConfirmedAuthorityRecord)
            : ClaimFailureShape(r) && r.Outcome is "InvalidInput" or "Busy" or "Unavailable" or "InvalidAuthority" or "RecoveryNotFound" or "PlacementStillOpen" or "CompletionConflict");
    private static bool ValidCompletionQueryResponse(LifecycleRecoveryResponse r, LifecycleRecoveryCompletionQueryRequest q) =>
        ValidClaimShape(r) && (r.Outcome == "Completed"
            ? r.Completion!.UserId == q.UserId && r.Completion.RecoveryId == q.RecoveryId && r.Completion.OriginalAuthorityKey == q.OriginalAuthorityKey && r.Completion.OriginalAuthoritySha256 == q.OriginalAuthoritySha256 && r.Completion.ConfirmedGeneration == q.ConfirmedGeneration && r.Completion.ConfirmedSha256 == q.ConfirmedSha256
            : ClaimFailureShape(r) && r.Outcome is "InvalidInput" or "Busy" or "Unavailable" or "NotFound" or "CompletionConflict");
    private static bool ValidClaimShape(LifecycleRecoveryResponse r)
    {
        if (!KnownClaimOutcome(r.Outcome) || r.Message is not "") return false;
        if (r.Outcome == "Ok") return r.Claim is not null && Claim(r.Claim) && r.Completion is null;
        if (r.Outcome == "Completed") return r.Claim is null && r.Completion is not null && ValidCompletion(r.Completion);
        return r.Claim is null && r.Completion is null;
    }
    private static bool ClaimFailureShape(LifecycleRecoveryResponse r) => r.Outcome is not ("Ok" or "Completed") && r.Claim is null && r.Completion is null;
    private static bool KnownClaimOutcome(string value) => value is "Ok" or "Completed" or "InvalidInput" or "Busy" or "Unavailable" or "RecoveryConflict" or "RecoveryAlreadyCompleted" or "ConsumerSuperseded" or "LineageMismatch" or "RecoveryNotFound" or "TerminalOnly" or "StaleClaim" or "OwnerNotNewer" or "LimitExceeded" or "InvalidTransition" or "InvalidAuthority" or "PlacementStillOpen" or "CompletionConflict" or "NotFound";
    private static bool ValidCompletion(LifecycleRecoveryCompletionReceipt r) => User(r.UserId) && GuidValue(r.RecoveryId) && AuthorityKey(r.OriginalAuthorityKey) && Hash(r.OriginalAuthoritySha256) && r.ConfirmedGeneration > 0 && Hash(r.ConfirmedSha256) && r.Outcome == "Completed";

    private static bool ValidLifecycleResponse<T>(LifecycleRecoveryLifecycleResponse r, T q, LifecycleRoute route) where T : LifecycleRecoveryLifecycleRequest
    {
        if (!Token(r.Outcome, 32) || !OptionalToken(r.Classification, 64) ||
            !OptionalGuid(r.SourcePlacementId) || r.SourceState is not ("" or "Active" or "Prepared" or "Closed") ||
            r.SourceFinalSequence is < 0 || r.SourceCloseReason is not ("" or "Sealed" or "PreparedCanceled") ||
            !OptionalGuid(r.DestinationPlacementId) || r.DestinationState is not ("" or "Active" or "Prepared" or "Closed") ||
            r.SwitchInputSha256 is null || (r.SwitchInputSha256.Length != 0 && !Hash(r.SwitchInputSha256))) return false;
        if (!ZoneLifecycleAuthorityCodec.TryDecode(q.CurrentAuthorityRecord, out ZoneLifecycleAuthorityRecord record)) return false;
        if (r.SourcePlacementId.Length != 0 && r.SourcePlacementId != record.OriginalC2.PlacementId) return false;
        bool empty = r.Classification.Length == 0 && r.SourcePlacementId.Length == 0 && r.SourceState.Length == 0 &&
            r.SourceFinalSequence is null && r.SourceCloseReason.Length == 0 && r.DestinationPlacementId.Length == 0 &&
            r.DestinationState.Length == 0 && r.SwitchInputSha256.Length == 0;
        if (empty) return LifecycleEmptyFailure(route, r.Outcome);
        if (r.DestinationPlacementId.Length != 0 && (record.Handoff is null || r.DestinationPlacementId != record.Handoff.Destination.PlacementId)) return false;
        if (r.SwitchInputSha256.Length != 0 && (record.Handoff is null || r.SwitchInputSha256 != SwitchHash(record))) return false;
        return route switch
        {
            LifecycleRoute.Inspect => ValidInspectResponse(r, record),
            LifecycleRoute.Close => ValidCloseResponse(r, record),
            LifecycleRoute.Switch => ValidSwitchResponse(r, record),
            LifecycleRoute.CancelPrepared => ValidCancelResponse(r, record),
            _ => false,
        };
    }

    private static bool LifecycleEmptyFailure(LifecycleRoute route, string outcome) =>
        outcome is "InvalidInput" or "Busy" or "Unavailable" or "InvalidAuthority" or "StaleClaim" or "LineageMismatch" or "RecoveryNotFound" ||
        route != LifecycleRoute.Inspect && outcome == "InvalidTransition" || route == LifecycleRoute.Switch && outcome == "RecoveryConflict";

    private static bool ValidInspectResponse(LifecycleRecoveryLifecycleResponse r, ZoneLifecycleAuthorityRecord record) => r.Classification switch
    {
        "Active" => record.OperationIntent is ZoneLifecycleOperationIntent.None or ZoneLifecycleOperationIntent.Close &&
            r.Outcome == "Ok" && Source(r, record, "Active") && NoSwitchPayload(r),
        "PendingClose" => record.OperationIntent == ZoneLifecycleOperationIntent.Close && r.Outcome == "Ok" && Source(r, record, "Active") && NoSwitchPayload(r),
        "RecordedClose" => record.OperationIntent == ZoneLifecycleOperationIntent.Close && r.Outcome == "Ok" && ClosedSource(r, record, record.Outbox.FinalSequence, "Sealed") && NoSwitchPayload(r),
        "PendingPreparedCancel" => record.OperationIntent == ZoneLifecycleOperationIntent.CancelPrepared && r.Outcome == "Ok" && Source(r, record, "Prepared") && NoSwitchPayload(r),
        "RecordedPreparedCancel" => record.OperationIntent == ZoneLifecycleOperationIntent.CancelPrepared && r.Outcome == "Ok" && ClosedSource(r, record, 0, "PreparedCanceled") && NoSwitchPayload(r),
        "PendingSwitch" => record.OperationIntent == ZoneLifecycleOperationIntent.Switch && r.Outcome == "Ok" &&
            Source(r, record, "Active") && Destination(r, record, "Prepared") && SwitchPayload(r, record),
        "RecordedSwitchHistorical" => record.OperationIntent == ZoneLifecycleOperationIntent.Switch && r.Outcome == "Ok" &&
            ClosedSource(r, record, record.Outbox.FinalSequence, "Sealed") && EmptyDestination(r) && SwitchPayload(r, record),
        "Conflict" => record.OperationIntent is ZoneLifecycleOperationIntent.Close or ZoneLifecycleOperationIntent.CancelPrepared &&
            r.Outcome == "RecoveryConflict" && Source(r, record) && NoSwitchPayload(r),
        "MissingCloseResult" => record.OperationIntent == ZoneLifecycleOperationIntent.Close && r.Outcome == "RecoveryConflict" && Source(r, record, "Active") && NoSwitchPayload(r),
        "MissingPreparedCancelResult" => record.OperationIntent == ZoneLifecycleOperationIntent.CancelPrepared && r.Outcome == "RecoveryConflict" && Source(r, record, "Prepared") && NoSwitchPayload(r),
        "ConflictingSwitchReceipt" => record.OperationIntent == ZoneLifecycleOperationIntent.Switch && r.Outcome == "RecoveryConflict" &&
            Source(r, record) && EmptyDestination(r) && SwitchPayload(r, record),
        "MissingSwitchReceipt" => record.OperationIntent == ZoneLifecycleOperationIntent.Switch && r.Outcome == "RecoveryConflict" &&
            SwitchStatePair(r, record) && SwitchPayload(r, record),
        "MissingSwitchPartner" => record.OperationIntent == ZoneLifecycleOperationIntent.Switch && r.Outcome == "RecoveryRequired" &&
            Source(r, record) && OptionalDestination(r, record) && SwitchPayload(r, record),
        "RecoveryRequired" => r.Outcome == "RecoveryRequired" && Source(r, record) &&
            (record.OperationIntent == ZoneLifecycleOperationIntent.Switch
                ? Destination(r, record) && SwitchPayload(r, record)
                : NoSwitchPayload(r)),
        _ => false,
    };

    private static bool ValidCloseResponse(LifecycleRecoveryLifecycleResponse r, ZoneLifecycleAuthorityRecord record) => r.Classification switch
    {
        "RecordedClose" => r.Outcome == "Ok" && ClosedSource(r, record, record.Outbox.FinalSequence, "Sealed") && NoSwitchPayload(r),
        "Conflict" => r.Outcome == "RecoveryConflict" && Source(r, record, "Closed") && NoSwitchPayload(r) ||
            r.Outcome == "FinalSequenceTooLow" && Source(r, record, "Active") && NoSwitchPayload(r),
        "RecoveryRequired" => r.Outcome == "RecoveryRequired" && Source(r, record, "Prepared") && NoSwitchPayload(r),
        _ => false,
    };

    private static bool ValidCancelResponse(LifecycleRecoveryLifecycleResponse r, ZoneLifecycleAuthorityRecord record) => r.Classification switch
    {
        "RecordedPreparedCancel" => r.Outcome == "Ok" && ClosedSource(r, record, 0, "PreparedCanceled") && NoSwitchPayload(r),
        "Conflict" => r.Outcome == "RecoveryConflict" && Source(r, record, "Closed") && NoSwitchPayload(r),
        "RecoveryRequired" => r.Outcome == "RecoveryRequired" && Source(r, record, "Active") && NoSwitchPayload(r),
        _ => false,
    };

    private static bool ValidSwitchResponse(LifecycleRecoveryLifecycleResponse r, ZoneLifecycleAuthorityRecord record) => r.Classification switch
    {
        "RecordedSwitchHistorical" => r.Outcome == "Ok" && SwitchPayload(r, record) &&
            (EmptySource(r) && EmptyDestination(r) || ClosedSource(r, record, record.Outbox.FinalSequence, "Sealed") && Destination(r, record, "Active")),
        "ConflictingSwitchReceipt" => r.Outcome == "RecoveryConflict" && EmptySource(r) && EmptyDestination(r) && SwitchPayload(r, record),
        "MissingSwitchReceipt" => r.Outcome == "RecoveryConflict" && ClosedSource(r, record, record.Outbox.FinalSequence, "Sealed") &&
            Destination(r, record, "Active") && SwitchPayload(r, record),
        "MissingSwitchPartner" => r.Outcome == "RecoveryRequired" && OptionalSource(r, record) && OptionalDestination(r, record) &&
            SwitchPayload(r, record),
        "RecoveryRequired" => r.Outcome == "RecoveryRequired" && Source(r, record) && Destination(r, record) && SwitchPayload(r, record),
        "Conflict" => r.Outcome == "FinalSequenceTooLow" && Source(r, record, "Active") && Destination(r, record, "Prepared") && SwitchPayload(r, record),
        _ => false,
    };

    private static bool Source(LifecycleRecoveryLifecycleResponse r, ZoneLifecycleAuthorityRecord record, string? state = null) =>
        r.SourcePlacementId == record.OriginalC2.PlacementId && (state is null || r.SourceState == state) && ValidSourceState(r);
    private static bool OptionalSource(LifecycleRecoveryLifecycleResponse r, ZoneLifecycleAuthorityRecord record) => EmptySource(r) || Source(r, record);
    private static bool ClosedSource(LifecycleRecoveryLifecycleResponse r, ZoneLifecycleAuthorityRecord record, long final, string reason) =>
        r.SourcePlacementId == record.OriginalC2.PlacementId && r.SourceState == "Closed" && r.SourceFinalSequence == final && r.SourceCloseReason == reason;
    private static bool ValidSourceState(LifecycleRecoveryLifecycleResponse r) => r.SourceState switch
    {
        "Active" or "Prepared" => r.SourceFinalSequence is null && r.SourceCloseReason.Length == 0,
        "Closed" => r.SourceFinalSequence is >= 0 && r.SourceCloseReason is "Sealed" or "PreparedCanceled",
        _ => false,
    };
    private static bool EmptySource(LifecycleRecoveryLifecycleResponse r) =>
        r.SourcePlacementId.Length == 0 && r.SourceState.Length == 0 && r.SourceFinalSequence is null && r.SourceCloseReason.Length == 0;
    private static bool Destination(LifecycleRecoveryLifecycleResponse r, ZoneLifecycleAuthorityRecord record, string? state = null) =>
        record.Handoff is not null && r.DestinationPlacementId == record.Handoff.Destination.PlacementId &&
        r.DestinationState.Length != 0 && (state is null || r.DestinationState == state);
    private static bool OptionalDestination(LifecycleRecoveryLifecycleResponse r, ZoneLifecycleAuthorityRecord record) => EmptyDestination(r) || Destination(r, record);
    private static bool EmptyDestination(LifecycleRecoveryLifecycleResponse r) => r.DestinationPlacementId.Length == 0 && r.DestinationState.Length == 0;
    private static bool SwitchStatePair(LifecycleRecoveryLifecycleResponse r, ZoneLifecycleAuthorityRecord record) =>
        Source(r, record, "Active") && Destination(r, record, "Prepared") ||
        ClosedSource(r, record, record.Outbox.FinalSequence, "Sealed") && Destination(r, record, "Active");
    private static bool SwitchPayload(LifecycleRecoveryLifecycleResponse r, ZoneLifecycleAuthorityRecord record) =>
        record.Handoff is not null && r.SwitchInputSha256 == SwitchHash(record);
    private static bool NoSwitchPayload(LifecycleRecoveryLifecycleResponse r) => EmptyDestination(r) && r.SwitchInputSha256.Length == 0;

    private static bool ValidEventResponse<T>(LifecycleRecoveryEventResponse r, T q, bool issue) where T : LifecycleRecoveryLifecycleRequest
    {
        byte[] saved = q switch { LifecycleRecoveryEventLeaseIssueRequest x => x.SavedEventBytes, LifecycleRecoveryEventSubmitRequest x => x.SavedEventBytes, _ => [] };
        if (!ZoneProgressEventSavedBytesCodec.TryDecode(saved, out ProgressServerEventEnvelope e)) return false;
        string hash = Convert.ToHexString(SHA256.HashData(saved)).ToLowerInvariant();
        if (!Token(r.Outcome, 64) || r.EventId != e.EventId || r.SavedBytesSha256 is null || (r.SavedBytesSha256.Length != 0 && r.SavedBytesSha256 != hash)) return false;
        if (issue && r.Outcome == "LeaseIssued") return !r.Recorded && r.Lease is not null && EventLease(r.Lease) &&
            EventLeaseMatchesRequest(r.Lease, q, e, hash);
        if (issue) return EventIssueFailureOutcome(r.Outcome) && !r.Recorded && r.Lease is null && r.SavedBytesSha256.Length == 0;
        if (r.Recorded) return RecordedEventOutcome(e.EventKind, r.Outcome) && r.Lease is null && r.SavedBytesSha256 == hash;
        return EventSubmitFailureOutcome(r.Outcome) && r.Lease is null && r.SavedBytesSha256.Length == 0;
    }
    private static bool ValidGatherResponse<T>(LifecycleRecoveryGatherResponse r, T q, bool issue) where T : LifecycleRecoveryLifecycleRequest
    {
        if (!Token(r.Outcome, 64) || r.PermitId is null || r.CommandInputHash is null || r.RecordedOutcome is null) return false;
        ZoneLifecycleAuthorityCodec.TryDecode(q.CurrentAuthorityRecord, out ZoneLifecycleAuthorityRecord record);
        ZoneLifecycleGatherPermit? permit = record?.LatestPermit;
        if (permit is null || r.PermitId.Length != 0 && r.PermitId != permit.PermitId || r.CommandEpoch != 0 && r.CommandEpoch != permit.CommandEpoch || r.Sequence != 0 && r.Sequence != permit.Sequence || r.CommandInputHash.Length != 0 && r.CommandInputHash != permit.CommandInputHash) return false;
        if (issue && r.Outcome == "LeaseIssued") return r.RecordedOutcome.Length == 0 && r.Lease is not null && GatherLease(r.Lease) &&
            GatherLeaseMatchesRequest(r.Lease, q, record!, permit);
        if (issue) return GatherFailureOutcome(r.Outcome, allowInvalidLease: false) && EmptyGatherPayload(r);
        if (r.Outcome is "Recorded" or "NotRecorded" or "IdempotencyConflict")
            return r.Lease is null && r.PermitId == permit.PermitId && r.CommandEpoch == permit.CommandEpoch &&
                r.Sequence == permit.Sequence && r.CommandInputHash == permit.CommandInputHash &&
                (r.Outcome == "Recorded" ? RecordedGatherOutcome(r.RecordedOutcome) : r.RecordedOutcome.Length == 0);
        return GatherFailureOutcome(r.Outcome, allowInvalidLease: true) && EmptyGatherPayload(r);
    }

    private static bool EventIssueFailureOutcome(string value) => value is "InvalidInput" or "Busy" or "Unavailable" or "InvalidAuthority" or "StaleClaim" or "LineageMismatch" or "RecoveryNotFound";
    private static bool EventSubmitFailureOutcome(string value) => EventIssueFailureOutcome(value) || value is "InvalidLease" or "PlayerNotRegistered" or "IdempotencyConflict" or "OutboxBackpressure";
    private static bool RecordedEventOutcome(string kind, string outcome) => kind switch
    {
        "EnemyKilled" => outcome is "Ok" or "UnknownEnemy" or "LimitReached" or "PlacementNotRegistered" or "PlacementMismatch" or "PlacementInactive",
        "ZoneVisited" => outcome is "Ok" or "NoChange" or "LimitReached" or "PlacementNotRegistered" or "PlacementMismatch" or "PlacementInactive",
        _ => false,
    };
    private static bool GatherFailureOutcome(string value, bool allowInvalidLease) => value is "InvalidInput" or "Busy" or "Unavailable" or "InvalidAuthority" or "StaleClaim" or "LineageMismatch" or "RecoveryNotFound" || allowInvalidLease && value == "InvalidLease";
    private static bool RecordedGatherOutcome(string value) => value is "Ok" or "StaleRevision" or "LimitExceeded" or "Cooldown" or "InvalidState" or "UnknownItem" or "SlotFull";
    private static bool EmptyGatherPayload(LifecycleRecoveryGatherResponse r) => r.PermitId.Length == 0 && r.CommandEpoch == 0 && r.Sequence == 0 && r.CommandInputHash.Length == 0 && r.RecordedOutcome.Length == 0 && r.Lease is null;

    private enum LifecycleRoute { Inspect, Close, Switch, CancelPrepared }

    private static bool LeaseClaim(string user, string recovery, long version, long generation, string hash, LifecycleRecoveryClaimLease c) => user == c.UserId && recovery == c.RecoveryId && version == c.ClaimVersion && generation == c.SidecarGeneration && hash == c.SidecarSha256;
    private static bool EventLeaseMatchesRequest(RecoveredZoneEventIngressLease lease, LifecycleRecoveryLifecycleRequest request, ProgressServerEventEnvelope e, string savedHash)
    {
        ZoneLifecycleAuthorityCodec.TryDecode(request.CurrentAuthorityRecord, out ZoneLifecycleAuthorityRecord record);
        LifecycleRecoveryTransportEvidence transport = request switch { LifecycleRecoveryEventLeaseIssueRequest r => r.CurrentTransport, LifecycleRecoveryEventSubmitRequest r => r.CurrentTransport, _ => new() };
        return LeaseClaim(lease.UserId, lease.RecoveryId, lease.ClaimVersion, lease.SidecarGeneration, lease.SidecarSha256, request.ExpectedClaim) &&
            lease.OriginalAuthoritySha256 == request.ExpectedClaim.OriginalAuthoritySha256 && lease.OriginalPlacementId == record.OriginalC2.PlacementId &&
            lease.OriginalZoneId == record.OriginalC2.ZoneId && lease.OriginalZoneName == record.OriginalC2.ZoneName &&
            lease.OriginalZoneGeneration == record.OriginalC2.ZoneGeneration && lease.OriginalSessionEpoch == record.OriginalC2.SessionEpoch &&
            lease.MinimumEventSequence == record.Outbox.LastAcknowledgedSequence + 1 && lease.MaximumEventSequence == record.Outbox.LastIssuedSequence &&
            lease.EventId == e.EventId && lease.EventSequence == e.EventSequence && lease.EventKind == e.EventKind && lease.TransferId == e.TransferId &&
            lease.SavedBytesSha256 == savedHash && TransportEquals(lease.CurrentTransport, transport);
    }
    private static bool GatherLeaseMatchesRequest(RecoveredGatherLifecycleLease lease, LifecycleRecoveryLifecycleRequest request, ZoneLifecycleAuthorityRecord record, ZoneLifecycleGatherPermit permit)
    {
        LifecycleRecoveryTransportEvidence transport = request switch { LifecycleRecoveryGatherLeaseIssueRequest r => r.CurrentTransport, NormalProgressLifecycleRecoveredGatherQuery r => r.CurrentTransport, _ => new() };
        return LeaseClaim(lease.UserId, lease.RecoveryId, lease.ClaimVersion, lease.SidecarGeneration, lease.SidecarSha256, request.ExpectedClaim) &&
            lease.OriginalAuthoritySha256 == request.ExpectedClaim.OriginalAuthoritySha256 && lease.PermitId == permit.PermitId &&
            lease.CommandEpoch == permit.CommandEpoch && lease.Sequence == permit.Sequence && lease.CommandInputHash == permit.CommandInputHash &&
            lease.FrozenRequestByteCount == permit.FrozenRequestByteCount && TransportEquals(lease.CurrentTransport, transport);
    }
    private static bool TransportEquals(LifecycleRecoveryTransportEvidence a, LifecycleRecoveryTransportEvidence b) =>
        a is not null && b is not null && a.GatewayInstanceId == b.GatewayInstanceId &&
        a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken &&
        a.ZoneRegistrationReference == b.ZoneRegistrationReference && a.ZoneConnectionAttempt == b.ZoneConnectionAttempt &&
        a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration &&
        a.GatewayHostGeneration == b.GatewayHostGeneration && a.RecoveryLeaseHolderId == b.RecoveryLeaseHolderId &&
        a.RecoveryLeaseRequestId == b.RecoveryLeaseRequestId && a.RecoveryLeaseZoneId == b.RecoveryLeaseZoneId &&
        a.RecoveryLeaseRuntimeGeneration == b.RecoveryLeaseRuntimeGeneration &&
        a.RecoveryLeaseUserId == b.RecoveryLeaseUserId && a.RecoveryLeaseSessionEpoch == b.RecoveryLeaseSessionEpoch &&
        a.RecoveryLeasePlacementId == b.RecoveryLeasePlacementId && a.RecoveryLeaseMode == b.RecoveryLeaseMode &&
        a.RecoveryLeaseFencingToken == b.RecoveryLeaseFencingToken &&
        a.RecoveryLeaseExpiresUnixMilliseconds == b.RecoveryLeaseExpiresUnixMilliseconds &&
        a.CurrentPeerValidated == b.CurrentPeerValidated &&
        a.CurrentZoneRegistrationValidated == b.CurrentZoneRegistrationValidated &&
        a.CurrentRecoveryLeaseValidated == b.CurrentRecoveryLeaseValidated;
    private static bool SameClaimIdentity(LifecycleRecoveryClaimLease a, LifecycleRecoveryClaimLease b) => a.UserId == b.UserId && a.RecoveryId == b.RecoveryId && a.OriginalAuthorityKey == b.OriginalAuthorityKey && a.OriginalAuthoritySha256 == b.OriginalAuthoritySha256 && a.RecoveryEpoch == b.RecoveryEpoch;
    private static bool Owner(LifecycleRecoveryClaimLease a, LifecycleRecoveryCurrentAuthority b) => a.GatewayInstanceId == b.GatewayInstanceId && a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken;
    private static bool Record(LifecycleRecoveryClaimLease claim, byte[] bytes) => ZoneLifecycleAuthorityCodec.TryDecode(bytes, out ZoneLifecycleAuthorityRecord record) && claim.UserId == record.OriginalC2.UserId && claim.RecoveryId == record.Correlations.RecoveryId && claim.OriginalAuthorityKey == LifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2) && claim.OriginalAuthoritySha256 == LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(record.OriginalC2) && claim.SidecarGeneration == record.Generation && claim.SidecarSha256 == Sha(bytes) && claim.MainPhase == record.Phase.ToString() && claim.PermitPhase == record.PermitPhase.ToString() && claim.RecoveryRole == record.Role.ToString() && claim.OperationIntent == record.OperationIntent.ToString() && claim.RecoveryAction == record.RecoveryAction.ToString() && claim.CorrelationId == RecordCorrelation(record);
    private static string RecordCorrelation(ZoneLifecycleAuthorityRecord record) => record.Correlations.TransferId.Length != 0 ? record.Correlations.TransferId : record.Correlations.RetirementId;
    private static string SwitchHash(ZoneLifecycleAuthorityRecord record) => ZonePlacementSwitchCanonical.ComputeSha256(new ZonePlacementSwitchRequest { Source = Placement(record.Handoff!.Source), Destination = Placement(record.Handoff.Destination), SourceFinalSequence = record.Outbox.FinalSequence, TransferId = record.Correlations.TransferId, HandoffId = record.Correlations.HandoffId, HandoffPayloadHash = record.Correlations.HandoffPayloadHash });
    private static ZonePlacementRequest Placement(ZoneLifecycleFullC2 value) => new() { ProtocolVersion = value.ProtocolVersion, UserId = value.UserId, SessionEpoch = value.SessionEpoch, AuthSessionId = value.AuthSessionId, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId, GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken, PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName };
    private static bool CompletionMatches(LifecycleRecoveryCompletionReceipt r, string user, string recovery, string key, string originalHash, byte[] record) => ZoneLifecycleAuthorityCodec.TryDecode(record, out ZoneLifecycleAuthorityRecord value) && r.UserId == user && r.RecoveryId == recovery && r.OriginalAuthorityKey == key && r.OriginalAuthoritySha256 == originalHash && r.ConfirmedGeneration == value.Generation && r.ConfirmedSha256 == Sha(record) && r.Outcome == "Completed";
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool ExactJson<T>(byte[] bytes)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(bytes);
            return doc.RootElement.ValueKind == JsonValueKind.Object && Exact(doc.RootElement, typeof(T));
        }
        catch (JsonException) { return false; }
    }
    private static bool Exact(JsonElement value, Type type)
    {
        string[] names = type == typeof(LifecycleRecoveryResponse) ? ["Outcome", "Claim", "Completion", "Message"] :
            type == typeof(LifecycleRecoveryCurrentConsumerLookupResponse) ? ["Outcome", "UserId", "RecoveryId", "OriginalAuthorityKey", "SidecarGeneration", "SidecarSha256", "CurrentOrdinaryConsumer"] :
            type == typeof(LifecycleRecoveryLifecycleResponse) ? ["Outcome", "Classification", "SourcePlacementId", "SourceState", "SourceFinalSequence", "SourceCloseReason", "DestinationPlacementId", "DestinationState", "SwitchInputSha256"] :
            type == typeof(LifecycleRecoveryEventResponse) ? ["Outcome", "Recorded", "EventId", "SavedBytesSha256", "Lease"] :
            type == typeof(LifecycleRecoveryGatherResponse) ? ["Outcome", "PermitId", "CommandEpoch", "Sequence", "CommandInputHash", "RecordedOutcome", "Lease"] : [];
        if (!Properties(value, names)) return false;
        if (type == typeof(LifecycleRecoveryCurrentConsumerLookupResponse)) return Nested(value, "CurrentOrdinaryConsumer", typeof(LifecycleRecoveryConsumerTuple));
        if (type == typeof(LifecycleRecoveryResponse)) return Nested(value, "Claim", typeof(LifecycleRecoveryClaimLease)) && Nested(value, "Completion", typeof(LifecycleRecoveryCompletionReceipt));
        if (type == typeof(LifecycleRecoveryEventResponse)) return Nested(value, "Lease", typeof(RecoveredZoneEventIngressLease));
        if (type == typeof(LifecycleRecoveryGatherResponse)) return Nested(value, "Lease", typeof(RecoveredGatherLifecycleLease));
        return true;
    }
    private static bool Nested(JsonElement parent, string name, Type type) { JsonElement e = parent.GetProperty(name); return e.ValueKind == JsonValueKind.Null || e.ValueKind == JsonValueKind.Object && ExactNested(e, type); }
    private static bool ExactNested(JsonElement e, Type type)
    {
        string[] names = type == typeof(LifecycleRecoveryClaimLease) ? ["UserId", "RecoveryId", "OriginalAuthorityKey", "OriginalAuthoritySha256", "GatewayInstanceId", "RoutingOwnerFencingToken", "RecoveryEpoch", "ClaimVersion", "SidecarGeneration", "SidecarSha256", "MainPhase", "PermitPhase", "RecoveryRole", "OperationIntent", "RecoveryAction", "CorrelationId", "Authority"] :
            type == typeof(LifecycleRecoveryConsumerTuple) ? ["SessionEpoch", "AuthSessionId", "ConsumerEpoch", "ConsumerClaimId", "GatewayInstanceId", "RoutingOwnerFencingToken"] :
            type == typeof(LifecycleRecoveryCompletionReceipt) ? ["UserId", "RecoveryId", "OriginalAuthorityKey", "OriginalAuthoritySha256", "ConfirmedGeneration", "ConfirmedSha256", "Outcome"] :
            type == typeof(RecoveredZoneEventIngressLease) ? ["UserId", "RecoveryId", "OriginalAuthoritySha256", "ClaimVersion", "SidecarGeneration", "SidecarSha256", "OriginalPlacementId", "OriginalZoneId", "OriginalZoneName", "OriginalZoneGeneration", "OriginalSessionEpoch", "MinimumEventSequence", "MaximumEventSequence", "EventId", "EventSequence", "EventKind", "TransferId", "SavedBytesSha256", "CurrentTransport", "Authority"] :
            type == typeof(RecoveredGatherLifecycleLease) ? ["UserId", "RecoveryId", "OriginalAuthoritySha256", "ClaimVersion", "SidecarGeneration", "SidecarSha256", "PermitId", "CommandEpoch", "Sequence", "CommandInputHash", "FrozenRequestByteCount", "CurrentTransport", "Authority"] :
            type == typeof(LifecycleRecoveryTransportEvidence) ? ["GatewayInstanceId", "RoutingOwnerFencingToken", "ZoneRegistrationReference", "ZoneConnectionAttempt", "ZoneId", "ZoneName", "ZoneGeneration", "GatewayHostGeneration", "RecoveryLeaseHolderId", "RecoveryLeaseRequestId", "RecoveryLeaseZoneId", "RecoveryLeaseRuntimeGeneration", "RecoveryLeaseUserId", "RecoveryLeaseSessionEpoch", "RecoveryLeasePlacementId", "RecoveryLeaseMode", "RecoveryLeaseFencingToken", "RecoveryLeaseExpiresUnixMilliseconds", "CurrentPeerValidated", "CurrentZoneRegistrationValidated", "CurrentRecoveryLeaseValidated"] : [];
        if (!Properties(e, names)) return false;
        return (type != typeof(RecoveredZoneEventIngressLease) && type != typeof(RecoveredGatherLifecycleLease)) || Nested(e, "CurrentTransport", typeof(LifecycleRecoveryTransportEvidence));
    }
    private static bool Properties(JsonElement e, string[] expected)
    {
        var found = new HashSet<string>(StringComparer.Ordinal); int count = 0;
        foreach (JsonProperty p in e.EnumerateObject()) { count++; if (!found.Add(p.Name) || !expected.Contains(p.Name, StringComparer.Ordinal)) return false; }
        return count == expected.Length;
    }

    private static LifecycleRecoveryResponse ClaimFailure(string outcome) => new() { Outcome = outcome };
    private static LifecycleRecoveryCurrentConsumerLookupResponse LookupFailure(string outcome) => new() { Outcome = outcome };
    private static LifecycleRecoveryLifecycleResponse LifecycleFailure(string outcome) => new() { Outcome = outcome };
    private static LifecycleRecoveryEventResponse EventFailure(string outcome) => new() { Outcome = outcome };
    private static LifecycleRecoveryGatherResponse GatherFailure(string outcome) => new() { Outcome = outcome };
    private static bool User(string? v) => TextWithCharacterLimit(v, 128, 512);
    private static bool Gateway(string? v) => !string.IsNullOrWhiteSpace(v) && v.Length <= 128 && StrictUtf8AtMost(v, 512);
    private static bool AuthorityKey(string? v) => v is not null && v == v.Trim() && TextWithCharacterLimit(v, 256, 1024);
    private static bool Authority(string? v)
    {
        if (v is not { Length: 43 } || v.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) return false;
        try { return Convert.FromBase64String(v.Replace('-', '+').Replace('_', '/') + "=").Length == 32; }
        catch (FormatException) { return false; }
    }
    private static bool Hash(string? v) => v is { Length: 64 } && v.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool UpperHash(string? v) => v is { Length: 64 } && v.All(static c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static bool GuidValue(string? v) => Guid.TryParseExact(v, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == v;
    private static bool GuidN(string? v) => Guid.TryParseExact(v, "N", out Guid id) && id != Guid.Empty && id.ToString("N") == v;
    private static bool OptionalGuid(string? v) => v is not null && (v.Length == 0 || GuidValue(v));
    private static bool Text(string? v, int max) => !string.IsNullOrWhiteSpace(v) && StrictUtf8AtMost(v, max);
    private static bool TextWithCharacterLimit(string? v, int characters, int bytes) => !string.IsNullOrWhiteSpace(v) && v.Length <= characters && StrictUtf8AtMost(v, bytes);
    private static bool EnumExact<T>(string? v) where T : struct, Enum => Enum.TryParse(v, false, out T parsed) && Enum.IsDefined(parsed) && parsed.ToString() == v;
    private static bool Token(string? v, int max) => !string.IsNullOrWhiteSpace(v) && v.Length <= max && v.All(static c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9');
    private static bool OptionalToken(string? v, int max) => v is not null && (v.Length == 0 || Token(v, max));
    private static bool StrictUtf8AtMost(string? v, int max) { try { return v is not null && new UTF8Encoding(false, true).GetByteCount(v) <= max; } catch (EncoderFallbackException) { return false; } }
    public void Dispose() { _slots.Dispose(); _http.Dispose(); }

    private sealed class FifoSlotGate(int concurrency) : IDisposable
    {
        private readonly object _sync = new();
        private readonly LinkedList<Waiter> _waiters = new();
        private readonly int _concurrency = concurrency;
        private int _running;
        private bool _disposed;

        internal ValueTask<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_running < _concurrency && _waiters.Count == 0)
                {
                    _running++;
                    return ValueTask.FromResult(true);
                }
                Waiter waiter = new();
                waiter.Node = _waiters.AddLast(waiter);
                return new ValueTask<bool>(WaitQueuedAsync(waiter, timeout, ct));
            }
        }

        private async Task<bool> WaitQueuedAsync(Waiter waiter, TimeSpan timeout, CancellationToken ct)
        {
            try
            {
                await waiter.Signal.Task.WaitAsync(timeout, ct);
                return true;
            }
            catch (TimeoutException)
            {
                if (CancelWaiting(waiter)) return false;
                await waiter.Signal.Task;
                return true;
            }
            catch (OperationCanceledException)
            {
                if (!CancelWaiting(waiter))
                {
                    await waiter.Signal.Task;
                    Release();
                }
                throw;
            }
        }

        internal void Release()
        {
            Waiter? granted = null;
            lock (_sync)
            {
                if (_waiters.First is not null)
                {
                    granted = _waiters.First.Value;
                    _waiters.RemoveFirst();
                    granted.Node = null;
                    granted.State = Waiter.Granted;
                }
                if (granted is null) _running--;
            }
            granted?.Signal.TrySetResult();
        }

        private bool CancelWaiting(Waiter waiter)
        {
            lock (_sync)
            {
                if (waiter.State != Waiter.Waiting) return false;
                waiter.State = Waiter.Cancelled;
                if (waiter.Node is not null) _waiters.Remove(waiter.Node);
                waiter.Node = null;
                return true;
            }
        }

        public void Dispose()
        {
            List<Waiter> disposed = [];
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                while (_waiters.Count != 0)
                {
                    Waiter waiter = _waiters.First!.Value;
                    _waiters.RemoveFirst();
                    waiter.Node = null;
                    waiter.State = Waiter.Disposed;
                    disposed.Add(waiter);
                }
            }
            foreach (Waiter waiter in disposed) waiter.Signal.TrySetException(new ObjectDisposedException(nameof(LifecycleRecoveryProgressClient)));
        }

        private sealed class Waiter
        {
            internal const int Waiting = 0;
            internal const int Granted = 1;
            internal const int Cancelled = 2;
            internal const int Disposed = 3;
            internal readonly TaskCompletionSource Signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal LinkedListNode<Waiter>? Node;
            internal int State;
        }
    }
}
