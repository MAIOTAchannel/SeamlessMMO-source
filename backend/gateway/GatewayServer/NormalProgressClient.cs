using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Seamless.Progression;

namespace GatewayServer;

/// <summary>
/// One immutable command body prepared before a Zone grant.  Its bytes are private so every transport retry
/// uses the exact same UTF-8 representation that the permit packet described.
/// </summary>
internal sealed class FrozenNormalProgressRequest
{
    private readonly byte[] _body;
    private readonly NormalProgressCommandEnvelope _envelope;

    internal FrozenNormalProgressRequest(NormalProgressCommandEnvelope envelope, byte[] body, string commandInputHash)
    {
        _envelope = envelope;
        _body = body;
        CommandInputHash = commandInputHash;
    }

    internal int BodyLength => _body.Length;
    internal string CommandInputHash { get; }
    internal NormalProgressCommandEnvelope CopyEnvelope() => NormalProgressClient.CopyEnvelope(_envelope);
    internal byte[] CopyBodyForTests() => _body.ToArray();
    internal ReadOnlyMemory<byte> BodyForTransport => _body;
}

/// <summary>Bounded Progress HTTP transport. Callers retain ordering and retry keys; this client never retries.</summary>
internal sealed class NormalProgressClient : IDisposable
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

    internal NormalProgressClient(Uri endpoint, string secret, HttpMessageHandler? handler = null, int concurrency = 16, int queueCapacity = 32, TimeSpan? queueTimeout = null, TimeSpan? requestTimeout = null)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.AbsolutePath != "/") throw new ArgumentException("A Progress HTTP origin is required.", nameof(endpoint));
        if (string.IsNullOrWhiteSpace(secret)) throw new ArgumentException("A service secret is required.", nameof(secret));
        if (concurrency is < 1 or > 256 || queueCapacity is < 0 or > 4096) throw new ArgumentOutOfRangeException(nameof(concurrency));
        _queueTimeout = queueTimeout ?? TimeSpan.FromSeconds(1); _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(3);
        if (_queueTimeout <= TimeSpan.Zero || _requestTimeout <= TimeSpan.Zero || _queueTimeout > TimeSpan.FromSeconds(30) || _requestTimeout > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        _capacity = checked(concurrency + queueCapacity); _slots = new SemaphoreSlim(concurrency, concurrency);
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = endpoint, Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Add("X-Progress-Secret", secret);
    }

    /// <summary>このクライアントが実際に使う待ち行列の期限（同時数の枠が空くのを待つ上限）。</summary>
    internal TimeSpan QueueTimeout => _queueTimeout;
    /// <summary>このクライアントが実際に使う要求の期限（1 回の HTTP 要求の上限）。</summary>
    internal TimeSpan RequestTimeout => _requestTimeout;

    internal Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken ct)
    {
        if (request is null) return Task.FromResult(new NormalSessionResponse { Outcome = "InvalidInput" });
        NormalSessionRequest frozen = Freeze(request);
        if (!ValidSession(frozen)) return Task.FromResult(new NormalSessionResponse { Outcome = "InvalidInput" });
        return SendAsync("/api/progress/normal/session", frozen, x => new NormalSessionResponse { Outcome = x }, x => ValidSessionResponse(x, frozen.UserId, frozen.ProtocolVersion == 2), ct);
    }

    internal Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken ct)
    {
        if (request is null) return Task.FromResult(new PlayerQueryResponse { Outcome = "InvalidInput" });
        PlayerQueryRequest frozen = Freeze(request);
        if (!ValidQuery(frozen)) return Task.FromResult(new PlayerQueryResponse { Outcome = "InvalidInput" });
        return SendAsync("/api/progress/normal/query", frozen, x => new PlayerQueryResponse { Outcome = x }, x => ValidQueryResponse(x, frozen.UserId), ct);
    }

    internal Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken ct)
    {
        if (request?.Command is null) return Task.FromResult(new NormalProgressResponse { Outcome = "InvalidInput" });
        NormalProgressCommandEnvelope frozen = Freeze(request);
        if (!ValidCommand(frozen)) return Task.FromResult(new NormalProgressResponse { Outcome = "InvalidInput" });
        long epoch = frozen.Command.CommandEpoch, sequence = frozen.Command.Sequence;
        return SendAsync("/api/progress/normal/command", frozen, x => new NormalProgressResponse { Outcome = x, CommandEpoch = epoch, NextSequence = sequence }, x => ValidCommandResponse(x, frozen), ct);
    }

    /// <summary>Freezes the exact command envelope and serializes it once for a permit-controlled retry lane.</summary>
    internal bool TryPrepareFrozen(NormalProgressCommandEnvelope request, out FrozenNormalProgressRequest? frozen)
    {
        frozen = null;
        if (request?.Command is null) return false;
        NormalProgressCommandEnvelope envelope = Freeze(request);
        if (!ValidCommand(envelope)) return false;
        byte[] body;
        try { body = JsonSerializer.SerializeToUtf8Bytes(envelope, Json); }
        catch (Exception exception) when (exception is JsonException or NotSupportedException) { return false; }
        // The Progress HTTP endpoint's existing bound remains authoritative.  The wider wire bound only
        // describes the packet field; it must not make a body executable that this client cannot send.
        if (body.Length is < 1 or > MaxRequestBytes) return false;
        frozen = new FrozenNormalProgressRequest(envelope, body, NormalProgressCommandHash.Compute(envelope.Command));
        return true;
    }

    /// <summary>Posts only a body created by <see cref="TryPrepareFrozen"/>; it never serializes again.</summary>
    internal Task<NormalProgressResponse> ExecuteFrozenAsync(FrozenNormalProgressRequest request, CancellationToken ct)
    {
        if (request is null || request.BodyLength is < 1 or > MaxRequestBytes) return Task.FromResult(new NormalProgressResponse { Outcome = "InvalidInput" });
        NormalProgressCommandEnvelope envelope = request.CopyEnvelope();
        long epoch = envelope.Command.CommandEpoch, sequence = envelope.Command.Sequence;
        return SendPayloadAsync("/api/progress/normal/command", request.BodyForTransport,
            x => new NormalProgressResponse { Outcome = x, CommandEpoch = epoch, NextSequence = sequence },
            x => ValidCommandResponse(x, envelope), ct);
    }

    /// <summary>
    /// Reads one frozen Gather command after a newer consumer has fenced the original owner.
    /// This is deliberately a separate, read-only endpoint and never falls back to ExecuteAsync.
    /// </summary>
    internal Task<NormalProgressRecordedQueryResponse> ReplayRecordedAsync(NormalProgressRecordedQueryRequest request, CancellationToken ct)
    {
        if (request?.Command is null) return Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome = "InvalidInput" });
        NormalProgressRecordedQueryRequest frozen = Freeze(request);
        if (!ValidRecordedQuery(frozen)) return Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome = "InvalidInput" });
        NormalProgressCommandEnvelope original = OriginalEnvelope(frozen);
        return SendAsync("/api/progress/normal/recorded-command", frozen,
            x => new NormalProgressRecordedQueryResponse { Outcome = x },
            x => ValidRecordedQueryResponse(x, original), ct, deserialize: DeserializeRecordedQueryResponseStrict);
    }

    /// <summary>Uses the retained permit identity only; this endpoint can never reconstruct a mutating Gather body.</summary>
    internal Task<NormalProgressRecordedQueryResponse> ReplayRecoveredGatherAsync(NormalProgressRecoveredGatherQueryRequest request, CancellationToken ct)
    {
        if (request is null) return Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome = "InvalidInput" });
        NormalProgressRecoveredGatherQueryRequest frozen = Freeze(request);
        if (!ValidRecoveredGatherQuery(frozen)) return Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome = "InvalidInput" });
        var original = new NormalProgressCommandEnvelope { ProtocolVersion = 2, UserId = frozen.UserId, SessionEpoch = frozen.OriginalSessionEpoch,
            AuthSessionId = frozen.OriginalAuthSessionId, ConsumerEpoch = frozen.OriginalConsumerEpoch, ConsumerClaimId = frozen.OriginalConsumerClaimId,
            GatewayInstanceId = frozen.OriginalGatewayInstanceId, RoutingOwnerFencingToken = frozen.OriginalRoutingOwnerFencingToken,
            Command = new NormalProgressCommand { CommandEpoch = frozen.CommandEpoch, Sequence = frozen.Sequence, Operation = "Gather" } };
        return SendAsync("/api/progress/normal/recovered-gather", frozen, x => new NormalProgressRecordedQueryResponse { Outcome = x },
            x => ValidRecordedQueryResponse(x, original), ct, deserialize: DeserializeRecordedQueryResponseStrict,
            invalidResponse: () => new NormalProgressRecordedQueryResponse { Outcome = "InvalidResponse" });
    }

    internal Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken ct) => SendInvalidationAsync(request, false, ct);
    internal Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken ct) => SendInvalidationAsync(request, true, ct);

    internal Task<ZonePlacementResponse> CancelPreparedPlacementAsync(PreparedPlacementCancelRequest request, CancellationToken ct)
    {
        if (request is null) return Task.FromResult(new ZonePlacementResponse { Outcome = "InvalidInput" });
        PreparedPlacementCancelRequest frozen = Freeze(request);
        if (!ValidCancel(frozen)) return Task.FromResult(new ZonePlacementResponse { Outcome = "InvalidInput", PlacementId = frozen.PlacementId });
        return SendAsync("/api/progress/placements/prepared/cancel", frozen, x => PlacementFailure(x, frozen.PlacementId), x => ValidPlacementResponse(x, frozen.PlacementId, "Cancel"), ct, frozen.ZoneId);
    }

    /// <summary>ゾーン死 attest 付きで残留 placement を閉じます。origin consumer の fencing をそのまま使います。</summary>
    internal Task<ZonePlacementResponse> OrphanClosePlacementAsync(OrphanPlacementCloseRequest request, CancellationToken ct)
    {
        if (request is null) return Task.FromResult(new ZonePlacementResponse { Outcome = "InvalidInput" });
        OrphanPlacementCloseRequest frozen = Freeze(request);
        if (!ValidOrphanClose(frozen)) return Task.FromResult(new ZonePlacementResponse { Outcome = "InvalidInput", PlacementId = frozen.PlacementId });
        return SendAsync("/api/progress/placements/orphan/close", frozen, x => PlacementFailure(x, frozen.PlacementId), x => ValidPlacementResponse(x, frozen.PlacementId, "OrphanClose"), ct, frozen.ZoneId);
    }

    internal Task<ZonePlacementResponse> PreparePlacementAsync(ZonePlacementRequest request, CancellationToken ct) =>
        SendPlacementAsync("/api/progress/placements/prepare", request, "Prepare", ct);

    internal Task<ZonePlacementResponse> ActivatePlacementAsync(ZonePlacementRequest request, CancellationToken ct) =>
        SendPlacementAsync("/api/progress/placements/activate", request, "Activate", ct);

    internal Task<ZonePlacementResponse> ClosePlacementAsync(ZonePlacementCloseRequest request, CancellationToken ct)
    {
        if (request?.Placement is null) return Task.FromResult(PlacementFailure("InvalidInput", request?.Placement?.PlacementId));
        ZonePlacementCloseRequest frozen = Freeze(request);
        if (!ValidPlacement(frozen.Placement) || frozen.FinalSequence < 0) return Task.FromResult(PlacementFailure("InvalidInput", frozen.Placement.PlacementId));
        return SendAsync("/api/progress/placements/close", frozen, x => PlacementFailure(x, frozen.Placement.PlacementId), x => ValidPlacementResponse(x, frozen.Placement.PlacementId, "Close"), ct, frozen.Placement.ZoneId);
    }

    internal Task<ZonePlacementResponse> SwitchPlacementAsync(ZonePlacementSwitchRequest request, CancellationToken ct)
    {
        if (request?.Source is null || request.Destination is null) return Task.FromResult(PlacementFailure("InvalidInput", request?.Destination?.PlacementId));
        ZonePlacementSwitchRequest frozen = Freeze(request);
        if (!ValidPlacement(frozen.Source) || !ValidPlacement(frozen.Destination) || frozen.SourceFinalSequence < 0 || !SameConsumer(frozen.Source, frozen.Destination) || frozen.Source.PlacementId == frozen.Destination.PlacementId ||
            !CanonicalGuid(frozen.TransferId) || !CanonicalGuid(frozen.HandoffId) || !ZonePlacementSwitchCanonical.IsLowerHexSha256(frozen.HandoffPayloadHash))
            return Task.FromResult(PlacementFailure("InvalidInput", frozen.Destination.PlacementId));
        return SendAsync("/api/progress/placements/switch", frozen, x => PlacementFailure(x, frozen.Destination.PlacementId), x => ValidPlacementResponse(x, frozen.Destination.PlacementId, "Switch"), ct, frozen.Source.ZoneId, frozen.Destination.ZoneId);
    }

    private Task<ZonePlacementResponse> SendPlacementAsync(string path, ZonePlacementRequest request, string operation, CancellationToken ct)
    {
        if (request is null) return Task.FromResult(PlacementFailure("InvalidInput", null));
        ZonePlacementRequest frozen = Freeze(request);
        if (!ValidPlacement(frozen)) return Task.FromResult(PlacementFailure("InvalidInput", frozen.PlacementId));
        return SendAsync(path, frozen, x => PlacementFailure(x, frozen.PlacementId), x => ValidPlacementResponse(x, frozen.PlacementId, operation), ct, frozen.ZoneId);
    }

    private Task<ProgressInvalidationResponse> SendInvalidationAsync(ProgressInvalidationRequest request, bool ack, CancellationToken ct)
    {
        if (request is null) return Task.FromResult(new ProgressInvalidationResponse { Outcome = "InvalidInput" });
        ProgressInvalidationRequest frozen = Freeze(request);
        if (!ValidInvalidationRequest(frozen, ack)) return Task.FromResult(new ProgressInvalidationResponse { Outcome = "InvalidInput" });
        return SendAsync(ack ? "/api/progress/invalidations/ack" : "/api/progress/invalidations/read", frozen, x => new ProgressInvalidationResponse { Outcome = x }, x => ValidInvalidations(x, ack), ct);
    }

    private static bool ValidSession(NormalSessionRequest r) => ValidUser(r.UserId) && (r.ProtocolVersion == 1 ? ValidSessionId(r.SessionId) && NoV2(r.AuthSessionId, 0, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken) : r.ProtocolVersion == 2 && r.SessionId == string.Empty && ValidConsumerWithoutEpoch(r.AuthSessionId, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken));
    private static bool ValidQuery(PlayerQueryRequest r) => ValidUser(r.UserId) && r.SessionEpoch > 0 && r.QueryKind == "Player" && (r.ProtocolVersion == 1 ? NoV2(r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken) : r.ProtocolVersion == 2 && ValidConsumer(r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken));
    private static bool ValidCommand(NormalProgressCommandEnvelope r) => ValidUser(r.UserId) && r.SessionEpoch > 0 && r.Command.CommandEpoch > 0 && r.Command.Sequence is > 0 and < long.MaxValue && r.Command.ExpectedProgressRevision >= 0 && Operations.Contains(r.Command.Operation, StringComparer.Ordinal) && TextValues(r.Command.ItemId, r.Command.RecipeId, r.Command.QuestId, r.Command.SkillId, r.Command.GatherNodeId) && (r.ProtocolVersion == 1 ? NoV2(r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken) : r.ProtocolVersion == 2 && ValidConsumer(r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken));
    private static bool ValidRecordedQuery(NormalProgressRecordedQueryRequest r) => r.ProtocolVersion == 2 && ValidUser(r.UserId) &&
        ValidAuthority(r.CurrentSessionEpoch, r.CurrentAuthSessionId, r.CurrentConsumerEpoch, r.CurrentConsumerClaimId, r.CurrentGatewayInstanceId, r.CurrentRoutingOwnerFencingToken) &&
        ValidAuthority(r.OriginalSessionEpoch, r.OriginalAuthSessionId, r.OriginalConsumerEpoch, r.OriginalConsumerClaimId, r.OriginalGatewayInstanceId, r.OriginalRoutingOwnerFencingToken) &&
        r.CurrentConsumerEpoch > r.OriginalConsumerEpoch && r.OriginalSessionEpoch <= r.CurrentSessionEpoch &&
        r.Command.Operation == "Gather" && r.Command.CommandEpoch > 0 && r.Command.Sequence is > 0 and < long.MaxValue && r.Command.ExpectedProgressRevision >= 0 &&
        TextValues(r.Command.ItemId, r.Command.RecipeId, r.Command.QuestId, r.Command.SkillId, r.Command.GatherNodeId);
    private static bool ValidRecoveredGatherQuery(NormalProgressRecoveredGatherQueryRequest r) => r.ProtocolVersion == 2 && ValidUser(r.UserId) &&
        ValidAuthority(r.CurrentSessionEpoch, r.CurrentAuthSessionId, r.CurrentConsumerEpoch, r.CurrentConsumerClaimId, r.CurrentGatewayInstanceId, r.CurrentRoutingOwnerFencingToken) &&
        ValidAuthority(r.OriginalSessionEpoch, r.OriginalAuthSessionId, r.OriginalConsumerEpoch, r.OriginalConsumerClaimId, r.OriginalGatewayInstanceId, r.OriginalRoutingOwnerFencingToken) &&
        r.CurrentSessionEpoch == r.OriginalSessionEpoch && r.CurrentAuthSessionId == r.OriginalAuthSessionId && r.CurrentConsumerEpoch > r.OriginalConsumerEpoch &&
        CanonicalGuid(r.PlacementId) && r.PlacementSessionEpoch == r.CurrentSessionEpoch && ValidZone(r.ZoneId) && ValidZone(r.ZoneName) &&
        r.CommandEpoch > 0 && r.Sequence is > 0 and < long.MaxValue && r.Operation == "Gather" && r.CommandInputHash is { Length: 64 } &&
        r.CommandInputHash.All(value => value is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static bool ValidInvalidationRequest(ProgressInvalidationRequest r, bool ack) => ValidUser(r.UserId) && r.SessionEpoch > 0 && r.AckThroughRevision >= 0 && (ack || r.AckThroughRevision == 0) && (r.ProtocolVersion == 1 ? NoV2(r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken) : r.ProtocolVersion == 2 && ValidConsumer(r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken));
    private static bool ValidCancel(PreparedPlacementCancelRequest r) => r.ProtocolVersion == 2 && ValidUser(r.UserId) && r.SessionEpoch > 0 && ValidConsumer(r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken) && CanonicalGuid(r.PlacementId) && ValidZone(r.ZoneId);
    private static bool ValidOrphanClose(OrphanPlacementCloseRequest r) => r.ProtocolVersion == 2 && ValidUser(r.UserId) && r.SessionEpoch > 0 && ValidConsumer(r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken) && CanonicalGuid(r.PlacementId) && ValidZone(r.ZoneId) && ValidZone(r.ZoneName) && r.ZoneHeartbeatExpiredForSec >= 0;
    private static bool ValidPlacement(ZonePlacementRequest r) => r.ProtocolVersion == 2 && ValidUser(r.UserId) && r.SessionEpoch > 0 && ValidConsumer(r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken) && CanonicalGuid(r.PlacementId) && ValidZone(r.ZoneId) && ValidZone(r.ZoneName);
    private static bool SameConsumer(ZonePlacementRequest source, ZonePlacementRequest destination) => source.ProtocolVersion == destination.ProtocolVersion && source.UserId == destination.UserId && source.SessionEpoch == destination.SessionEpoch && source.AuthSessionId == destination.AuthSessionId && source.ConsumerEpoch == destination.ConsumerEpoch && source.ConsumerClaimId == destination.ConsumerClaimId && source.GatewayInstanceId == destination.GatewayInstanceId && source.RoutingOwnerFencingToken == destination.RoutingOwnerFencingToken;
    private static ZonePlacementResponse PlacementFailure(string outcome, string? placementId) => new() { Outcome = outcome, PlacementId = placementId ?? string.Empty };
    private static bool ValidPlacementResponse(ZonePlacementResponse response, string placementId, string operation) => response.PlacementId == placementId && response.Outcome is "Ok" or "InvalidInput" or "Busy" or "Unavailable" or "PlayerNotRegistered" or "SessionExpired" or "ConsumerSuperseded" or "ZoneIdentityMismatch" || response.PlacementId == placementId && operation switch
    {
        "Prepare" => response.Outcome == "IdempotencyConflict",
        "Activate" => response.Outcome is "InvalidPlacement" or "IdempotencyConflict" or "ActivePlacementExists",
        "Close" => response.Outcome is "InvalidPlacement" or "IdempotencyConflict" or "FinalSequenceTooLow",
        "Switch" => response.Outcome is "InvalidPlacement" or "IdempotencyConflict" or "ActivePlacementExists" or "FinalSequenceTooLow",
        "Cancel" => response.Outcome is "InvalidPlacement" or "IdempotencyConflict",
        "OrphanClose" => response.Outcome is "InvalidPlacement" or "IdempotencyConflict" or "RecoveryRequired" or "ConsumerSuperseded",
        _ => false,
    };

    private static bool ValidSessionResponse(NormalSessionResponse r, string user, bool canonical)
    {
        if (r.Outcome is not ("Ok" or "InvalidInput" or "Busy" or "Unavailable" or "SessionRegistrationConflict" or "SessionExpired" or "ConsumerSuperseded" or "LegacyMigrationRequired" or "PlacementDrainRequired" or "LimitExceeded")) return false;
        if (r.Outcome != "Ok") return r.Player is null && r.RecoveryPlacementHint is null && r.SessionEpoch == 0 && r.CommandEpoch == 0 && r.NextSequence == 0 && r.ConsumerEpoch == 0;
        return r.SessionEpoch > 0 && r.CommandEpoch > 0 && r.NextSequence > 0 && (!canonical || r.ConsumerEpoch > 0) && (canonical || r.ConsumerEpoch == 0) && ValidCatalog(r.CatalogVersion, r.CatalogFingerprint) && ValidPlayer(r.Player, user, r.CatalogVersion, r.CatalogFingerprint) && (canonical ? ValidRecoveryPlacementHint(r.RecoveryPlacementHint, r.SessionEpoch) : r.RecoveryPlacementHint is null);
    }
    private static bool ValidRecoveryPlacementHint(RecoveryPlacementHint? hint, long sessionEpoch) => hint is null || hint.State == "Active" && CanonicalGuid(hint.PlacementId) && ValidZone(hint.ZoneId) && ValidZone(hint.ZoneName) && hint.SessionEpoch == sessionEpoch;

    private static bool ValidQueryResponse(PlayerQueryResponse r, string user) => r.Outcome is "Ok" or "InvalidInput" or "Busy" or "Unavailable" or "SessionExpired" or "ConsumerSuperseded" && (r.Outcome != "Ok" ? r.Player is null && r.CatalogVersion == 0 && r.CatalogFingerprint == string.Empty : ValidCatalog(r.CatalogVersion, r.CatalogFingerprint) && ValidPlayer(r.Player, user, r.CatalogVersion, r.CatalogFingerprint));
    internal static bool ValidCommandResponse(NormalProgressResponse? r, NormalProgressCommandEnvelope request)
    {
        if (r is null) return false;
        NormalProgressCommand c = request.Command;
        if (r.CommandEpoch != c.CommandEpoch || r.NextSequence <= 0 || r.ProgressRevision < 0 || r.ChangedDomains is null) return false;
        if (r.Recorded)
        {
            if (r.NextSequence != c.Sequence + 1 || !RecordedOutcome(c.Operation, r.Outcome)) return false;
            if (r.Outcome != "Ok") return r.Player is null && r.ChangedDomains.Length == 0;
            PlayerSnapshot? player = r.Player;
            return player is not null && ValidChangedDomains(c.Operation, r.ChangedDomains) &&
                player.UserId == request.UserId && player.ProgressRevision == r.ProgressRevision;
        }
        if (r.Player is not null || r.ChangedDomains.Length != 0) return false;
        return r.Outcome switch { "SequenceOutOfOrder" or "IdempotencyConflict" => r.NextSequence > 0, "InvalidInput" or "SessionExpired" or "ConsumerSuperseded" or "CommandEpochExpired" or "Busy" or "Unavailable" or "OutboxBackpressure" => r.NextSequence == c.Sequence, _ => false };
    }
    private static bool ValidRecordedQueryResponse(NormalProgressRecordedQueryResponse? response, NormalProgressCommandEnvelope original) => response is not null && response.Outcome switch
    {
        "Recorded" => response.RecordedResponse is { Recorded: true } && ValidCommandResponse(response.RecordedResponse, original),
        "NotRecorded" or "InvalidInput" or "Busy" or "Unavailable" or "SessionExpired" or "ConsumerSuperseded" or "IdempotencyConflict" or "InvalidPlacement" => response.RecordedResponse is null,
        _ => false,
    };
    private static NormalProgressRecordedQueryResponse? DeserializeRecordedQueryResponseStrict(byte[] bytes)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            JsonElement root = document.RootElement;
            if (!HasExactProperties(root, ["Outcome", "RecordedResponse", "Message"]) ||
                root.GetProperty("Outcome").ValueKind != JsonValueKind.String ||
                root.GetProperty("Message").ValueKind != JsonValueKind.String ||
                !NormalProgressResponseJson(root.GetProperty("RecordedResponse"))) return null;
            return JsonSerializer.Deserialize<NormalProgressRecordedQueryResponse>(bytes, Json);
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }
    private static bool NormalProgressResponseJson(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return true;
        return HasExactProperties(value, ["Outcome", "Recorded", "CommandEpoch", "NextSequence", "ProgressRevision", "ChangedDomains", "Player", "Message"]) &&
            value.GetProperty("Outcome").ValueKind == JsonValueKind.String &&
            value.GetProperty("Recorded").ValueKind is JsonValueKind.True or JsonValueKind.False &&
            value.GetProperty("CommandEpoch").TryGetInt64(out _) && value.GetProperty("NextSequence").TryGetInt64(out _) &&
            value.GetProperty("ProgressRevision").TryGetInt64(out _) && StringArray(value.GetProperty("ChangedDomains")) &&
            PlayerJson(value.GetProperty("Player")) && value.GetProperty("Message").ValueKind == JsonValueKind.String;
    }
    private static bool PlayerJson(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return true;
        return HasExactProperties(value, ["CatalogVersion", "UserId", "ProgressRevision", "Gold", "Inventory", "Equipment", "DiscoveredItems", "Status", "ClaimedExperience", "Quests", "LearnedSkillIds", "SkillLoadout", "EnemyKills", "CatalogFingerprint"]) &&
            value.GetProperty("CatalogVersion").TryGetInt32(out _) && value.GetProperty("UserId").ValueKind == JsonValueKind.String &&
            value.GetProperty("ProgressRevision").TryGetInt64(out _) && value.GetProperty("Gold").TryGetInt64(out _) &&
            InventoryJson(value.GetProperty("Inventory")) && EquipmentJson(value.GetProperty("Equipment")) && DiscoveredJson(value.GetProperty("DiscoveredItems")) &&
            StatusJson(value.GetProperty("Status")) && value.GetProperty("ClaimedExperience").TryGetInt64(out _) && QuestsJson(value.GetProperty("Quests")) &&
            StringArray(value.GetProperty("LearnedSkillIds")) && StringArray(value.GetProperty("SkillLoadout")) && EnemyKillsJson(value.GetProperty("EnemyKills")) &&
            value.GetProperty("CatalogFingerprint").ValueKind == JsonValueKind.String;
    }
    private static bool InventoryJson(JsonElement value) => JsonArray(value, item => HasExactProperties(item, ["StackId", "Slot", "ItemId", "DefinitionVersion", "Quantity"]) && item.GetProperty("StackId").ValueKind == JsonValueKind.String && item.GetProperty("Slot").TryGetInt32(out _) && item.GetProperty("ItemId").ValueKind == JsonValueKind.String && item.GetProperty("DefinitionVersion").TryGetInt32(out _) && item.GetProperty("Quantity").TryGetInt64(out _));
    private static bool EquipmentJson(JsonElement value) => JsonArray(value, item => HasExactProperties(item, ["EquipmentSlot", "StackId", "ItemId", "DefinitionVersion"]) && item.GetProperty("EquipmentSlot").TryGetInt32(out _) && item.GetProperty("StackId").ValueKind == JsonValueKind.String && item.GetProperty("ItemId").ValueKind == JsonValueKind.String && item.GetProperty("DefinitionVersion").TryGetInt32(out _));
    private static bool DiscoveredJson(JsonElement value) => JsonArray(value, item => HasExactProperties(item, ["ItemId", "DefinitionVersion"]) && item.GetProperty("ItemId").ValueKind == JsonValueKind.String && item.GetProperty("DefinitionVersion").TryGetInt32(out _));
    private static bool StatusJson(JsonElement value) => HasExactProperties(value, ["Level", "Experience", "UnspentSkillPoints", "CharacterClass"]) && value.GetProperty("Level").TryGetInt32(out _) && value.GetProperty("Experience").TryGetInt64(out _) && value.GetProperty("UnspentSkillPoints").TryGetInt32(out _) && value.GetProperty("CharacterClass").TryGetInt32(out _);
    private static bool QuestsJson(JsonElement value) => JsonArray(value, item => HasExactProperties(item, ["QuestId", "Status", "ObjectiveCounts"]) && item.GetProperty("QuestId").ValueKind == JsonValueKind.String && item.GetProperty("Status").TryGetInt32(out _) && JsonArray(item.GetProperty("ObjectiveCounts"), count => count.TryGetInt64(out _)));
    private static bool EnemyKillsJson(JsonElement value) => JsonArray(value, item => HasExactProperties(item, ["EnemyId", "Count"]) && item.GetProperty("EnemyId").ValueKind == JsonValueKind.String && item.GetProperty("Count").TryGetInt64(out _));
    private static bool StringArray(JsonElement value) => JsonArray(value, item => item.ValueKind == JsonValueKind.String);
    private static bool JsonArray(JsonElement value, Func<JsonElement, bool> valid) => value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(valid);
    private static bool HasExactProperties(JsonElement value, string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        JsonProperty[] properties = value.EnumerateObject().ToArray();
        return properties.Length == expected.Length && properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() == expected.Length &&
            properties.Select(property => property.Name).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }
    private static bool ValidInvalidations(ProgressInvalidationResponse r, bool ack)
    {
        if (r.Events is null || r.Outcome is not ("Ok" or "InvalidInput" or "SessionExpired" or "ConsumerSuperseded" or "Busy" or "Unavailable")) return false;
        if (r.Outcome != "Ok") return r.Events.Length == 0 && !r.Remaining;
        if (ack) return r.Events.Length == 0;
        if (r.Events.Length > 64 || r.Remaining && r.Events.Length != 64) return false;
        long previous = 0; HashSet<Guid> ids = [];
        foreach (ProgressInvalidation? item in r.Events) { if (item is null || !CanonicalGuid(item.OutboxId) || !ids.Add(Guid.ParseExact(item.OutboxId, "D")) || item.ProgressRevision <= previous || string.IsNullOrWhiteSpace(item.EventKind) || item.EventKind.Length > 128 || item.EventId is null || item.EventId.Length != 0 && !CanonicalGuid(item.EventId)) return false; previous = item.ProgressRevision; }
        return true;
    }
    private static bool ValidPlayer(PlayerSnapshot? p, string user, int catalogVersion, string fingerprint) => p is not null && p.UserId == user && p.ProgressRevision >= 0 && p.CatalogVersion == catalogVersion && ValidCatalog(p.CatalogVersion, p.CatalogFingerprint) && p.CatalogFingerprint == fingerprint && p.Inventory is not null && p.Equipment is not null && p.DiscoveredItems is not null && p.Status is not null && p.Quests is not null && p.LearnedSkillIds is not null && p.SkillLoadout is not null && p.EnemyKills is not null && p.Inventory.All(x => x is not null && CanonicalGuid(x.StackId) && x.Slot >= 0 && TextValue(x.ItemId) && x.DefinitionVersion > 0 && x.Quantity > 0) && p.Equipment.All(x => x is not null && CanonicalGuid(x.StackId) && x.EquipmentSlot >= 0 && TextValue(x.ItemId) && x.DefinitionVersion > 0) && p.DiscoveredItems.All(x => x is not null && TextValue(x.ItemId) && x.DefinitionVersion > 0) && p.Quests.All(x => x is not null && TextValue(x.QuestId) && x.ObjectiveCounts is not null) && p.LearnedSkillIds.All(TextValue) && p.SkillLoadout.All(x => x is not null) && p.EnemyKills.All(x => x is not null && TextValue(x.EnemyId) && x.Count >= 0) && p.Status.Level > 0 && p.Status.Experience >= 0 && p.Status.UnspentSkillPoints >= 0;
    // Event transport receives the catalog identity from the authenticated Progress response itself.
    // Keep its snapshot checks identical to normal progress rather than maintaining a weaker copy.
    internal static bool ValidCanonicalPlayer(PlayerSnapshot? player, string user, long progressRevision) =>
        player is not null && player.ProgressRevision == progressRevision &&
        ValidPlayer(player, user, player.CatalogVersion, player.CatalogFingerprint);
    private static bool ValidCatalog(int version, string fingerprint) => version > 0 && !string.IsNullOrWhiteSpace(fingerprint) && Encoding.UTF8.GetByteCount(fingerprint) <= 512;
    private static bool ValidUser(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && StrictUtf8AtMost(value, 512);
    private static bool ValidSessionId(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256;
    private static bool ValidZone(string? value) => !string.IsNullOrWhiteSpace(value) && StrictUtf8AtMost(value, 128);
    internal static bool TextValue(string? value) => value is not null && Encoding.UTF8.GetByteCount(value) <= 128;
    private static bool TextValues(params string?[] values) => values.All(TextValue);
    private static bool CanonicalGuid(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
    private static bool ValidConsumerWithoutEpoch(string auth, string claim, string gateway, long token) => CanonicalGuid(auth) && CanonicalGuid(claim) && ValidGateway(gateway) && token > 0;
    private static bool ValidConsumer(string auth, long epoch, string claim, string gateway, long token) => epoch > 0 && ValidConsumerWithoutEpoch(auth, claim, gateway, token);
    private static bool ValidAuthority(long sessionEpoch, string auth, long consumerEpoch, string claim, string gateway, long token) =>
        sessionEpoch > 0 && ValidConsumer(auth, consumerEpoch, claim, gateway, token);
    private static bool ValidGateway(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && StrictUtf8AtMost(value, 512);
    private static bool StrictUtf8AtMost(string? value, int maximum) { try { return value is not null && new UTF8Encoding(false, true).GetByteCount(value) <= maximum; } catch (EncoderFallbackException) { return false; } }
    private static bool NoV2(string auth, long epoch, string claim, string gateway, long token) => auth == string.Empty && epoch == 0 && claim == string.Empty && gateway == string.Empty && token == 0;
    internal static bool RecordedOutcome(string operation, string outcome) => outcome is "Ok" or "StaleRevision" or "LimitExceeded" || operation == "Gather" && outcome == "Cooldown" || operation switch { "UseItem" => outcome is "InvalidState", "DiscardItem" => outcome is "InvalidState" or "NotEnoughItems", "Craft" => outcome is "UnknownRecipe" or "NotEnoughItems" or "SlotFull", "Gather" => outcome is "InvalidState" or "UnknownItem" or "SlotFull", "Equip" or "Unequip" => outcome is "InvalidState" or "SlotFull", "Buy" => outcome is "InvalidState" or "UnknownItem" or "NotEnoughGold" or "SlotFull", "Sell" => outcome is "InvalidState" or "UnknownItem" or "NotEnoughItems", "SetCharacterClass" => outcome is "InvalidState" or "NoChange", "AcceptQuest" => outcome is "UnknownQuest" or "InvalidState" or "TooManyActive", "AbandonQuest" => outcome is "UnknownQuest" or "InvalidState", "ClaimQuestReward" => outcome is "UnknownQuest" or "InvalidState" or "LimitReached", "UnlockSkill" => outcome is "UnknownSkill" or "AlreadyLearned" or "LevelTooLow" or "ParentNotLearned" or "NotEnoughPoints", "AssignSkillLoadout" => outcome is "InvalidSlot" or "UnknownSkill" or "Locked", _ => false };
    internal static bool ValidChangedDomains(string operation, string[] domains) =>
        domains.Length > 0 && domains.Distinct(StringComparer.Ordinal).Count() == domains.Length && operation switch
        {
            "UseItem" or "DiscardItem" => domains.SequenceEqual(["Inventory"]),
            "Craft" or "Gather" => domains.SequenceEqual(["Inventory"]) || domains.SequenceEqual(["Compendium", "Inventory"]) ||
                                   domains.SequenceEqual(["Inventory", "Quest"]) || domains.SequenceEqual(["Compendium", "Inventory", "Quest"]),
            "Equip" => domains.SequenceEqual(["Equipment", "Inventory"]) || domains.SequenceEqual(["Equipment", "Inventory", "Quest"]),
            "Unequip" => domains.SequenceEqual(["Equipment", "Inventory"]),
            "Buy" or "Sell" => domains.SequenceEqual(["Inventory", "Wallet"]),
            "SetCharacterClass" => domains.SequenceEqual(["Status"]),
            "AcceptQuest" or "AbandonQuest" => domains.SequenceEqual(["Quest"]),
            "ClaimQuestReward" => domains.SequenceEqual(["Quest", "Status"]),
            "UnlockSkill" => domains.SequenceEqual(["Skill", "Status"]),
            "AssignSkillLoadout" => domains.SequenceEqual(["Skill"]),
            _ => false,
        };

    private Task<TResponse> SendAsync<TRequest, TResponse>(string path, TRequest frozen, Func<string, TResponse> failure, Func<TResponse, bool> validate, CancellationToken ct, string? zoneId = null, string? destinationZoneId = null, Func<byte[], TResponse?>? deserialize = null, Func<TResponse>? invalidResponse = null) where TResponse : class
    {
        byte[] payload; try { payload = JsonSerializer.SerializeToUtf8Bytes(frozen, Json); } catch (Exception exception) when (exception is JsonException or NotSupportedException) { return Task.FromResult(failure("InvalidInput")); }
        if (payload.Length > MaxRequestBytes) return Task.FromResult(failure("InvalidInput"));
        return SendPayloadAsync(path, payload, failure, validate, ct, zoneId, destinationZoneId, deserialize, invalidResponse);
    }

    private async Task<TResponse> SendPayloadAsync<TResponse>(string path, ReadOnlyMemory<byte> payload, Func<string, TResponse> failure, Func<TResponse, bool> validate, CancellationToken ct, string? zoneId = null, string? destinationZoneId = null, Func<byte[], TResponse?>? deserialize = null, Func<TResponse>? invalidResponse = null) where TResponse : class
    {
        if (payload.Length > MaxRequestBytes) return failure("InvalidInput");
        if (Interlocked.Increment(ref _pending) > _capacity)
        {
            Interlocked.Decrement(ref _pending);
            GatewayMetrics.RecordRouteOperation(GatewayRouteEndpoint.Progress, GatewayRouteCategory.Progress,
                GatewayRouteOutcome.Dropped, 0);
            return failure("Busy");
        }
        long started = Stopwatch.GetTimestamp();
        GatewayRouteOutcome outcome = GatewayRouteOutcome.Error;
        bool acquired = false;
        try
        {
            acquired = await _slots.WaitAsync(_queueTimeout, ct);
            if (!acquired)
            {
                outcome = GatewayRouteOutcome.Dropped;
                return failure("Busy");
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(_requestTimeout);
            using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(payload.ToArray()) }; message.Content.Headers.ContentType = new("application/json");
            if (zoneId is not null) message.Headers.Add("X-Progress-Zone-Id", zoneId);
            if (destinationZoneId is not null) message.Headers.Add("X-Progress-Destination-Zone-Id", destinationZoneId);
            using HttpResponseMessage response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                outcome = (int)response.StatusCode is >= 400 and < 500 ? GatewayRouteOutcome.Rejected : GatewayRouteOutcome.Error;
                LogUnavailable("HttpStatus", path, started, ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture));
                return failure("Unavailable");
            }
            if (response.Content.Headers.ContentLength > MaxResponseBytes) { LogUnavailable("ContentLengthTooLarge", path, started); return failure("Unavailable"); }
            await using Stream body = await response.Content.ReadAsStreamAsync(deadline.Token); using var buffer = new MemoryStream(); byte[] chunk = new byte[8192];
            while (true) { int count = await body.ReadAsync(chunk, deadline.Token); if (count == 0) break; if (buffer.Length + count > MaxResponseBytes) { LogUnavailable("BodyTooLarge", path, started); return failure("Unavailable"); } buffer.Write(chunk, 0, count); }
            byte[] responseBytes = buffer.ToArray();
            TResponse? result = deserialize is null ? JsonSerializer.Deserialize<TResponse>(responseBytes, Json) : deserialize(responseBytes);
            if (result is not null && validate(result))
            {
                outcome = GatewayRouteOutcome.Ok;
                return result;
            }
            LogUnavailable("InvalidResponse", path, started);
            return invalidResponse?.Invoke() ?? failure("Unavailable");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { LogUnavailable("Timeout", path, started); return failure("Unavailable"); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException) { LogUnavailable("TransportException", path, started, exception.GetType().Name); return failure("Unavailable"); }
        finally
        {
            GatewayMetrics.RecordRouteOperation(GatewayRouteEndpoint.Progress, GatewayRouteCategory.Progress,
                outcome, Stopwatch.GetElapsedTime(started).TotalSeconds);
            if (acquired) _slots.Release();
            Interlocked.Decrement(ref _pending);
        }
    }

    /// <summary>
    /// 診断ログの出力先。既定は標準出力。テストは差し替えて行を受け取る。
    /// </summary>
    internal Action<string> DiagnosticLog { get; set; } = Console.WriteLine;

    /// <summary>
    /// <c>Unavailable</c> を返す原因を 1 行で残す。形は <c>[DBG-PROGRESS-SEND-FAILED] source=… cause=… operation=… elapsedMs=…</c>。
    /// 出すのは原因の種類、操作名（固定の経路名か command の操作名）、経過時間、任意の短い補足（HTTP の状態コードか例外の型名）だけ。
    /// 応答の本文、トークン、利用者の識別子、例外のメッセージは出さない。
    /// </summary>
    internal static string FormatUnavailable(string source, string cause, string operation, TimeSpan elapsed, string? detail = null)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"[DBG-PROGRESS-SEND-FAILED] source={source} cause={cause} operation={LogToken(operation)} elapsedMs={elapsed.TotalMilliseconds:0}{(detail is null ? string.Empty : " detail=" + LogToken(detail))}");

    /// <summary>ログの 1 項目を、英数字と <c>/ - _ .</c> だけの 64 文字以内にする。改行や空白で行の形を崩させない。</summary>
    private static string LogToken(string value)
    {
        if (string.IsNullOrEmpty(value)) return "none";
        Span<char> buffer = stackalloc char[Math.Min(value.Length, 64)];
        for (int i = 0; i < buffer.Length; i++)
        {
            char c = value[i];
            buffer[i] = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '/' or '-' or '_' or '.' ? c : '?';
        }
        return new string(buffer);
    }

    private void LogUnavailable(string cause, string path, long started, string? detail = null)
    {
        // 診断の失敗で要求の結果を変えない。
        try { DiagnosticLog(FormatUnavailable("client", cause, path, Stopwatch.GetElapsedTime(started), detail)); } catch { }
    }

    private static NormalSessionRequest Freeze(NormalSessionRequest r) => new() { ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionId = r.SessionId, AuthSessionId = r.AuthSessionId, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken };
    private static PlayerQueryRequest Freeze(PlayerQueryRequest r) => new() { ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken, QueryKind = r.QueryKind };
    private static ProgressInvalidationRequest Freeze(ProgressInvalidationRequest r) => new() { ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AckThroughRevision = r.AckThroughRevision, AuthSessionId = r.AuthSessionId, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken };
    private static PreparedPlacementCancelRequest Freeze(PreparedPlacementCancelRequest r) => new() { ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken, PlacementId = r.PlacementId, ZoneId = r.ZoneId };
    private static OrphanPlacementCloseRequest Freeze(OrphanPlacementCloseRequest r) => new() { ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken, PlacementId = r.PlacementId, ZoneId = r.ZoneId, ZoneName = r.ZoneName, ZoneHeartbeatExpiredForSec = r.ZoneHeartbeatExpiredForSec };
    private static ZonePlacementRequest Freeze(ZonePlacementRequest r) => new() { ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken, PlacementId = r.PlacementId, ZoneId = r.ZoneId, ZoneName = r.ZoneName };
    private static ZonePlacementCloseRequest Freeze(ZonePlacementCloseRequest r) => new() { Placement = Freeze(r.Placement), FinalSequence = r.FinalSequence };
    private static ZonePlacementSwitchRequest Freeze(ZonePlacementSwitchRequest r) => new() { Source = Freeze(r.Source), Destination = Freeze(r.Destination), SourceFinalSequence = r.SourceFinalSequence, TransferId = r.TransferId, HandoffId = r.HandoffId, HandoffPayloadHash = r.HandoffPayloadHash };
    internal static NormalProgressCommandEnvelope CopyEnvelope(NormalProgressCommandEnvelope r) => new() { ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken, Command = new() { CommandEpoch = r.Command.CommandEpoch, Sequence = r.Command.Sequence, ExpectedProgressRevision = r.Command.ExpectedProgressRevision, Operation = r.Command.Operation, SlotIndex = r.Command.SlotIndex, Count = r.Command.Count, ItemId = r.Command.ItemId, RecipeId = r.Command.RecipeId, EquipmentSlot = r.Command.EquipmentSlot, QuestId = r.Command.QuestId, SkillId = r.Command.SkillId, LoadoutSlot = r.Command.LoadoutSlot, CharacterClass = r.Command.CharacterClass, GatherNodeId = r.Command.GatherNodeId } };
    private static NormalProgressCommandEnvelope Freeze(NormalProgressCommandEnvelope r) => CopyEnvelope(r);
    private static NormalProgressRecordedQueryRequest Freeze(NormalProgressRecordedQueryRequest r) => new()
    {
        ProtocolVersion = r.ProtocolVersion, UserId = r.UserId,
        CurrentSessionEpoch = r.CurrentSessionEpoch, CurrentAuthSessionId = r.CurrentAuthSessionId, CurrentConsumerEpoch = r.CurrentConsumerEpoch,
        CurrentConsumerClaimId = r.CurrentConsumerClaimId, CurrentGatewayInstanceId = r.CurrentGatewayInstanceId, CurrentRoutingOwnerFencingToken = r.CurrentRoutingOwnerFencingToken,
        OriginalSessionEpoch = r.OriginalSessionEpoch, OriginalAuthSessionId = r.OriginalAuthSessionId, OriginalConsumerEpoch = r.OriginalConsumerEpoch,
        OriginalConsumerClaimId = r.OriginalConsumerClaimId, OriginalGatewayInstanceId = r.OriginalGatewayInstanceId, OriginalRoutingOwnerFencingToken = r.OriginalRoutingOwnerFencingToken,
        Command = FreezeCommand(r.Command),
    };
    private static NormalProgressRecoveredGatherQueryRequest Freeze(NormalProgressRecoveredGatherQueryRequest r) => new()
    {
        ProtocolVersion=r.ProtocolVersion, UserId=r.UserId, CurrentSessionEpoch=r.CurrentSessionEpoch, CurrentAuthSessionId=r.CurrentAuthSessionId,
        CurrentConsumerEpoch=r.CurrentConsumerEpoch, CurrentConsumerClaimId=r.CurrentConsumerClaimId, CurrentGatewayInstanceId=r.CurrentGatewayInstanceId, CurrentRoutingOwnerFencingToken=r.CurrentRoutingOwnerFencingToken,
        OriginalSessionEpoch=r.OriginalSessionEpoch, OriginalAuthSessionId=r.OriginalAuthSessionId, OriginalConsumerEpoch=r.OriginalConsumerEpoch, OriginalConsumerClaimId=r.OriginalConsumerClaimId,
        OriginalGatewayInstanceId=r.OriginalGatewayInstanceId, OriginalRoutingOwnerFencingToken=r.OriginalRoutingOwnerFencingToken,
        PlacementId=r.PlacementId, ZoneId=r.ZoneId, ZoneName=r.ZoneName, PlacementSessionEpoch=r.PlacementSessionEpoch,
        CommandEpoch=r.CommandEpoch, Sequence=r.Sequence, Operation=r.Operation, CommandInputHash=r.CommandInputHash,
    };
    private static NormalProgressCommandEnvelope OriginalEnvelope(NormalProgressRecordedQueryRequest r) => new()
    {
        ProtocolVersion = 2, UserId = r.UserId, SessionEpoch = r.OriginalSessionEpoch, AuthSessionId = r.OriginalAuthSessionId,
        ConsumerEpoch = r.OriginalConsumerEpoch, ConsumerClaimId = r.OriginalConsumerClaimId, GatewayInstanceId = r.OriginalGatewayInstanceId,
        RoutingOwnerFencingToken = r.OriginalRoutingOwnerFencingToken, Command = FreezeCommand(r.Command),
    };
    private static NormalProgressCommand FreezeCommand(NormalProgressCommand r) => new()
    {
        CommandEpoch = r.CommandEpoch, Sequence = r.Sequence, ExpectedProgressRevision = r.ExpectedProgressRevision, Operation = r.Operation,
        SlotIndex = r.SlotIndex, Count = r.Count, ItemId = r.ItemId, RecipeId = r.RecipeId, EquipmentSlot = r.EquipmentSlot,
        QuestId = r.QuestId, SkillId = r.SkillId, LoadoutSlot = r.LoadoutSlot, CharacterClass = r.CharacterClass, GatherNodeId = r.GatherNodeId,
    };
    private static readonly string[] Operations = ["UseItem", "DiscardItem", "Craft", "Gather", "Equip", "Unequip", "Buy", "Sell", "SetCharacterClass", "AcceptQuest", "AbandonQuest", "ClaimQuestReward", "UnlockSkill", "AssignSkillLoadout"];
    public void Dispose() => _http.Dispose();
}

/// <summary>
/// <see cref="NormalProgressClient"/> の期限の設定。低速なストレージの配備（Pi の SD カード）で、既定値
/// （待ち行列 1 秒、要求 3 秒）を環境変数で延ばすためのもの。
/// 未設定と空は「既定値を使う」（null）。それ以外は 1〜30 の整数でなければならず、不正な値は例外にする
/// （起動時に呼ぶ側が起動失敗に倒す。黙って既定値に戻すと、設定が効いていないことに気づけない）。
/// </summary>
internal sealed record NormalProgressClientTimeouts(TimeSpan? QueueTimeout = null, TimeSpan? RequestTimeout = null)
{
    /// <summary>
    /// このクライアントの、全体の同時数の枠（同時 16 件）が空くのを待つ上限。既定 1 秒。
    /// 利用者ごとの直列化の待ち（<see cref="CoordinatorQueueTimeoutVariable"/>）とは別の待ちで、別の変数で設定する。
    /// </summary>
    internal const string ClientQueueTimeoutVariable = "GATEWAY_PROGRESS_CLIENT_QUEUE_TIMEOUT_SECONDS";
    /// <summary>
    /// 利用者ごとの直列化の待ち（RemoteProgressCoordinator）の上限。このクライアントの期限には使わない。
    /// 読み方と範囲が同じなので、名前をここに置いている。
    /// </summary>
    internal const string CoordinatorQueueTimeoutVariable = "GATEWAY_PROGRESS_QUEUE_TIMEOUT_SECONDS";
    /// <summary>1 回の HTTP 要求の上限。</summary>
    internal const string RequestTimeoutVariable = "GATEWAY_PROGRESS_REQUEST_TIMEOUT_SECONDS";

    internal static NormalProgressClientTimeouts FromEnvironment(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        return new(ReadSeconds(read, ClientQueueTimeoutVariable), ReadSeconds(read, RequestTimeoutVariable));
    }

    /// <summary>未設定と空は null。1〜30 の整数は、その秒数。それ以外は <see cref="InvalidOperationException"/>。</summary>
    internal static TimeSpan? ReadSeconds(Func<string, string?> read, string name)
    {
        string value = read(name) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int seconds) ||
            seconds is < 1 or > 30)
            throw new InvalidOperationException($"{name} must be an integer from 1 through 30.");
        return TimeSpan.FromSeconds(seconds);
    }
}
