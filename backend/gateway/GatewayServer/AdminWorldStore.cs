using System.Globalization;
using System.Text.Json;
using Seamless.Admin;

namespace GatewayServer;

/// <summary>
/// 管理ワールド文書の小さな durable store。Zone のライブ状態を保存する責務は持たず、
/// Gateway が受け取った検証済み snapshot を CAS と request id で一度だけ版上げします。
/// </summary>
internal sealed class AdminWorldStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        IncludeFields = true,
        PropertyNamingPolicy = null,
        PropertyNameCaseInsensitive = false,
        WriteIndented = false,
    };

    private readonly object _gate = new();
    private readonly string _directory;

    internal AdminWorldStore(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new AdminWorldStoreConfigurationException("SEAMLESS_ADMIN_WORLD_STORE must name a writable persistent directory.");
        string resolved = directory;
        try
        {
            _directory = resolved = Path.GetFullPath(directory);
            Directory.CreateDirectory(_directory);
            // An existing read-only directory also needs to fail before listeners start.
            string probe = Path.Combine(_directory, $".write-probe-{Guid.NewGuid():N}");
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                1, FileOptions.DeleteOnClose);
            stream.WriteByte(0);
            stream.Flush(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new AdminWorldStoreConfigurationException(
                $"SEAMLESS_ADMIN_WORLD_STORE directory '{resolved}' is not writable or is invalid ({ex.GetType().Name}). " +
                "Set SEAMLESS_ADMIN_WORLD_STORE to the intended persistent directory and grant write access. " +
                "The default is 'admin-worlds' relative to the working directory; no data was relocated.", ex);
        }
    }

    internal static AdminWorldStore FromEnvironment() => new(Environment.GetEnvironmentVariable("SEAMLESS_ADMIN_WORLD_STORE") ?? "admin-worlds");

    internal bool TrySave(string requestId, string sourceZoneName, AdminWorldDocumentDto document, out AdminWorldDocumentDto saved, out string errorCode)
    {
        saved = new AdminWorldDocumentDto();
        errorCode = string.Empty;
        if (!AdminContractValidation.IsRequestId(requestId) || !AdminContractValidation.IsIdentifier(sourceZoneName) || !AdminContractValidation.IsWorldDocument(document, out errorCode)) return false;

        lock (_gate)
        {
            if (!TryReadEnvelope(document.WorldId, out AdminWorldEnvelope envelope, out errorCode)) return false;
            if (envelope.RequestResults.TryGetValue(requestId, out string? priorSaveId) && envelope.Versions.TryGetValue(priorSaveId, out AdminWorldDocumentDto? prior))
            {
                saved = Clone(prior);
                return true;
            }

            long currentRevision = envelope.Document?.Revision ?? 0;
            if (!TryMergeZoneSnapshot(envelope.Document, sourceZoneName, document, out saved, out errorCode)) return false;
            saved.Revision = checked(currentRevision + 1);
            saved.SaveId = Guid.NewGuid().ToString("N");
            saved.SavedAtUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // 保存メタデータと他 Zone を含む最終 JSON が load/build/wire の上限内であることを、
            // 永続化する前に確認します。各 snapshot 単独の検証だけでは合成後のサイズを保証できません。
            if (System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(saved, Json)) > AdminContractValidation.MaximumWorldJsonLength)
            {
                saved = new AdminWorldDocumentDto();
                errorCode = "WorldLimit";
                return false;
            }
            envelope.Document = Clone(saved);
            envelope.Versions[saved.SaveId] = Clone(saved);
            envelope.RequestResults[requestId] = saved.SaveId;
            TrimRequestHistory(envelope.RequestResults);
            if (!TryWriteEnvelope(saved.WorldId, envelope, out errorCode))
            {
                saved = new AdminWorldDocumentDto();
                return false;
            }
            return true;
        }
    }

    internal bool TryLoad(string worldId, string saveId, out AdminWorldDocumentDto document, out string errorCode)
    {
        document = new AdminWorldDocumentDto();
        errorCode = string.Empty;
        if (!AdminContractValidation.IsIdentifier(worldId)) { errorCode = "InvalidWorld"; return false; }
        lock (_gate)
        {
            if (!TryReadEnvelope(worldId, out AdminWorldEnvelope envelope, out errorCode)) return false;
            if (string.IsNullOrWhiteSpace(saveId))
            {
                if (envelope.Document is null) { errorCode = "NotFound"; return false; }
                document = Clone(envelope.Document);
                return true;
            }
            if (!AdminContractValidation.IsIdentifier(saveId) || !envelope.Versions.TryGetValue(saveId, out AdminWorldDocumentDto? saved)) { errorCode = "NotFound"; return false; }
            document = Clone(saved);
            return true;
        }
    }

    internal IReadOnlyList<AdminWorldMetadataDto> ListMetadata()
    {
        lock (_gate)
        {
            var result = new List<AdminWorldMetadataDto>();
            foreach (string path in Directory.EnumerateFiles(_directory, "*.world.json", SearchOption.TopDirectoryOnly))
            {
                string worldId = Path.GetFileName(path)[..^".world.json".Length];
                if (!AdminContractValidation.IsIdentifier(worldId) || !TryReadEnvelope(worldId, out AdminWorldEnvelope envelope, out _)) continue;
                result.AddRange(envelope.Versions.Values.Select(Metadata));
            }
            // wire payload は一括 response のため、UI の保存版 chooser に新しい 100 件だけ返す。
            return result.OrderBy(item => item.WorldId, StringComparer.Ordinal).ThenByDescending(item => item.Revision).Take(100).ToArray();
        }
    }

    internal bool TryGetMetadata(string worldId, out AdminWorldMetadataDto metadata, out string errorCode)
    {
        metadata = new AdminWorldMetadataDto();
        if (!AdminContractValidation.IsIdentifier(worldId)) { errorCode = "InvalidWorld"; return false; }
        lock (_gate)
        {
            if (!TryReadEnvelope(worldId, out AdminWorldEnvelope envelope, out errorCode) || envelope.Document is null) { if (errorCode.Length == 0) errorCode = "NotFound"; return false; }
            metadata = Metadata(envelope.Document);
        }
        return true;
    }

    private bool TryReadEnvelope(string worldId, out AdminWorldEnvelope envelope, out string errorCode)
    {
        envelope = new AdminWorldEnvelope();
        errorCode = string.Empty;
        string path = PathFor(worldId);
        if (!File.Exists(path)) return true;
        try
        {
            envelope = JsonSerializer.Deserialize<AdminWorldEnvelope>(File.ReadAllText(path), Json) ?? new AdminWorldEnvelope();
            envelope.Versions ??= new Dictionary<string, AdminWorldDocumentDto>(StringComparer.Ordinal);
            envelope.RequestResults ??= new Dictionary<string, string>(StringComparer.Ordinal);
            if (envelope.Document is not null && (!AdminContractValidation.IsWorldDocument(envelope.Document, out _) || envelope.Document.WorldId != worldId))
                throw new JsonException("Stored document is invalid.");
            foreach ((string saveId, AdminWorldDocumentDto version) in envelope.Versions)
                if (!AdminContractValidation.IsIdentifier(saveId) || !AdminContractValidation.IsWorldDocument(version, out _) || version.WorldId != worldId || version.SaveId != saveId)
                    throw new JsonException("Stored version is invalid.");
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            errorCode = "WorldStoreUnavailable";
            return false;
        }
    }

    private bool TryWriteEnvelope(string worldId, AdminWorldEnvelope envelope, out string errorCode)
    {
        errorCode = string.Empty;
        string path = PathFor(worldId);
        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(envelope, Json));
            File.Move(temporaryPath, path, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            errorCode = "WorldStoreUnavailable";
            return false;
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
        }
    }

    private string PathFor(string worldId)
    {
        if (!AdminContractValidation.IsIdentifier(worldId)) throw new ArgumentException("Invalid world id.", nameof(worldId));
        return Path.Combine(_directory, worldId + ".world.json");
    }

    private static AdminWorldDocumentDto Clone(AdminWorldDocumentDto document) =>
        JsonSerializer.Deserialize<AdminWorldDocumentDto>(JsonSerializer.Serialize(document, Json), Json)!;

    /// <summary>Zone snapshot はその zone の永続状態だけを持つため、以前保存した他 zone を置換しません。</summary>
    private static bool TryMergeZoneSnapshot(AdminWorldDocumentDto? previous, string sourceZoneName, AdminWorldDocumentDto incoming,
        out AdminWorldDocumentDto merged, out string errorCode)
    {
        merged = new AdminWorldDocumentDto();
        errorCode = string.Empty;
        AdminWorldZoneSpecificationDto[] incomingSpecs = incoming.ZoneSpecifications.Where(item => item.ZoneName == sourceZoneName).ToArray();
        if (incomingSpecs.Length != 1 || incoming.ZoneSpecifications.Length != 1 || incoming.Placements.Any(item => item.ZoneName != sourceZoneName) ||
            incoming.EnemyTuningOverrides.Any(item => item.ZoneName != sourceZoneName))
        {
            errorCode = "InvalidZoneSnapshot";
            return false;
        }

        if (previous is null) { merged = Clone(incoming); return true; }
        merged = Clone(incoming);
        merged.ZoneSpecifications = previous.ZoneSpecifications.Where(item => item.ZoneName != sourceZoneName).Append(incomingSpecs[0]).ToArray();
        merged.Placements = previous.Placements.Where(item => item.ZoneName != sourceZoneName).Concat(incoming.Placements).ToArray();
        merged.EnemyTuningOverrides = previous.EnemyTuningOverrides.Where(item => item.ZoneName != sourceZoneName).Concat(incoming.EnemyTuningOverrides).ToArray();
        if (!AdminContractValidation.IsWorldDocument(merged, out errorCode)) return false;
        return true;
    }

    private static AdminWorldMetadataDto Metadata(AdminWorldDocumentDto document) => new()
    {
        WorldId = document.WorldId,
        SaveId = document.SaveId,
        Revision = document.Revision,
        SourceRevision = document.SourceRevision,
        SavedAtUnixMilliseconds = document.SavedAtUnixMilliseconds,
    };

    private static void TrimRequestHistory(Dictionary<string, string> saves)
    {
        const int maximumEntries = 256;
        if (saves.Count <= maximumEntries) return;
        foreach (string requestId in saves.OrderBy(pair => pair.Key, StringComparer.Ordinal).Take(saves.Count - maximumEntries).Select(pair => pair.Key).ToArray())
            saves.Remove(requestId);
    }

    private sealed class AdminWorldEnvelope
    {
        public AdminWorldDocumentDto? Document { get; set; }
        public Dictionary<string, AdminWorldDocumentDto> Versions { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> RequestResults { get; set; } = new(StringComparer.Ordinal);
    }
}

internal sealed class AdminWorldStoreConfigurationException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>Build worker との filesystem queue 境界。ユーザー入力の path は一切受け取りません。</summary>
internal sealed class AdminBuildJobStore
{
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true, PropertyNamingPolicy = null, PropertyNameCaseInsensitive = false };
    private readonly string _directory;

    internal AdminBuildJobStore(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("A build job directory is required.", nameof(directory));
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
    }

    internal static AdminBuildJobStore? FromEnvironment()
    {
        string? directory = Environment.GetEnvironmentVariable("SEAMLESS_ADMIN_BUILD_QUEUE");
        if (string.IsNullOrWhiteSpace(directory)) return null;
        return new AdminBuildJobStore(directory);
    }

    internal bool TryEnqueue(AdminWorldDocumentDto document, AdminBuildTarget target, out AdminBuildJobDescriptorDto descriptor, out string errorCode)
    {
        descriptor = new AdminBuildJobDescriptorDto();
        errorCode = string.Empty;
        if (!AdminContractValidation.IsWorldDocument(document, out errorCode)) return false;
        if (target is not (AdminBuildTarget.Windows or AdminBuildTarget.Linux)) { errorCode = "InvalidTarget"; return false; }
        string worldJson = JsonSerializer.Serialize(document, Json);
        if (System.Text.Encoding.UTF8.GetByteCount(worldJson) > AdminContractValidation.MaximumWorldJsonLength) { errorCode = "WorldLimit"; return false; }
        string jobId = Guid.NewGuid().ToString("N");
        descriptor = new AdminBuildJobDescriptorDto
        {
            JobId = jobId, WorldId = document.WorldId, Revision = document.Revision, WorldJson = worldJson,
            Target = target == AdminBuildTarget.Windows ? "windows" : "linux", CreatedAtUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        try
        {
            using var stream = new FileStream(Path.Combine(_directory, jobId + ".request.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(stream, descriptor, Json);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            errorCode = "BuildQueueUnavailable";
            descriptor = new AdminBuildJobDescriptorDto();
            return false;
        }
    }

    internal bool TryGetStatus(string jobId, out AdminBuildJobStatusDto status, out string errorCode)
    {
        status = new AdminBuildJobStatusDto();
        errorCode = string.Empty;
        if (!AdminContractValidation.IsIdentifier(jobId)) { errorCode = "InvalidJob"; return false; }
        string path = Path.Combine(_directory, jobId + ".status.json");
        if (!File.Exists(path)) { errorCode = "NotFound"; return false; }
        try
        {
            status = JsonSerializer.Deserialize<AdminBuildJobStatusDto>(File.ReadAllText(path), Json) ?? new AdminBuildJobStatusDto();
            if (status.JobId != jobId || !AdminContractValidation.IsIdentifier(status.WorldId) || status.Revision < 1 ||
                status.State is not ("Running" or "Succeeded" or "Failed")) throw new JsonException("Invalid build status.");
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            errorCode = "BuildQueueUnavailable";
            return false;
        }
    }
}
