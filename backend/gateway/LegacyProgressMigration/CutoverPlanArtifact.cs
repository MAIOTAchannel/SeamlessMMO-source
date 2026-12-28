using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Seamless.LegacyProgress;

internal sealed record CutoverCatalogReference(string Path, string RawSha256);

internal sealed record CutoverPlanSource(
    string LogicalId,
    string StoreKind,
    string ConnectionReference,
    string SourceIdentitySha256,
    string SourceManifestSha256,
    string PlanSha256);

/// <summary>Strict, bounded, secret-free binding for one reviewed cutover.</summary>
internal sealed record CutoverPlanArtifact
{
    internal const int ProtocolVersion = 1;
    internal const int MaximumArtifactBytes = 1_048_576;
    private const int MaximumStringBytes = 4_096;
    private static readonly Regex EnvironmentName = new("^[A-Z][A-Z0-9_]{0,127}$", RegexOptions.CultureInvariant);

    internal required int Version { get; init; }
    internal required Guid OperationId { get; init; }
    internal required string TargetIdentitySha256 { get; init; }
    internal required string BatchManifestSha256 { get; init; }
    internal required string CutoverPlanSha256 { get; init; }
    internal required CutoverCatalogReference ItemsCatalog { get; init; }
    internal required CutoverCatalogReference QuestsCatalog { get; init; }
    internal required CutoverCatalogReference SkillsCatalog { get; init; }
    internal required LegacyCatalogIdentity CatalogIdentity { get; init; }
    internal required IReadOnlyList<CutoverPlanSource> Sources { get; init; }

    internal static CutoverPlanArtifact Create(
        Guid operationId, string targetIdentitySha256, string batchManifestSha256,
        CutoverCatalogReference itemsCatalog, CutoverCatalogReference questsCatalog, CutoverCatalogReference skillsCatalog,
        LegacyCatalogIdentity catalogIdentity, IReadOnlyList<CutoverPlanSource> sources)
    {
        var unsigned = new CutoverPlanArtifact
        {
            Version = ProtocolVersion, OperationId = operationId, TargetIdentitySha256 = targetIdentitySha256,
            BatchManifestSha256 = batchManifestSha256, CutoverPlanSha256 = new string('0', 64),
            ItemsCatalog = itemsCatalog, QuestsCatalog = questsCatalog, SkillsCatalog = skillsCatalog,
            CatalogIdentity = catalogIdentity, Sources = sources is null
                ? throw Invalid("A source list is required.")
                : Array.AsReadOnly(sources.ToArray()),
        };
        Validate(unsigned, false);
        return unsigned with { CutoverPlanSha256 = ComputeHash(unsigned) };
    }

    internal static async Task<CutoverPlanArtifact> LoadAsync(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path)) throw Invalid("A cutover plan path is required.");
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is < 1 or > MaximumArtifactBytes) throw Invalid("The cutover plan exceeds the supported size.");
            byte[] bytes = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            if (await stream.ReadAsync(new byte[1], cancellationToken) != 0) throw Invalid("The cutover plan changed while it was read.");
            return ParseUtf8(bytes);
        }
        catch (LegacyMigrationException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { throw new LegacyMigrationException("InvalidCutoverPlan", "The cutover plan could not be read.", exception); }
    }

    internal static CutoverPlanArtifact ParseUtf8(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumArtifactBytes) throw Invalid("The cutover plan exceeds the supported size.");
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 16 });
            JsonElement root = document.RootElement;
            RequireObject(root, ["protocolVersion", "operationId", "targetIdentitySha256", "batchManifestSha256", "cutoverPlanSha256", "catalogs", "catalogIdentity", "sources"]);
            JsonElement catalogs = root.GetProperty("catalogs");
            RequireObject(catalogs, ["items", "quests", "skills"]);
            JsonElement identity = root.GetProperty("catalogIdentity");
            RequireObject(identity, ["itemsSha256", "questsSha256", "skillsSha256"]);
            var result = new CutoverPlanArtifact
            {
                Version = ReadInt(root, "protocolVersion"),
                OperationId = Guid.TryParse(ReadString(root, "operationId"), out Guid operation) ? operation : throw Invalid("The operation id is invalid."),
                TargetIdentitySha256 = ReadString(root, "targetIdentitySha256"),
                BatchManifestSha256 = ReadString(root, "batchManifestSha256"),
                CutoverPlanSha256 = ReadString(root, "cutoverPlanSha256"),
                ItemsCatalog = ReadCatalog(catalogs.GetProperty("items")), QuestsCatalog = ReadCatalog(catalogs.GetProperty("quests")), SkillsCatalog = ReadCatalog(catalogs.GetProperty("skills")),
                CatalogIdentity = new LegacyCatalogIdentity(ReadString(identity, "itemsSha256"), ReadString(identity, "questsSha256"), ReadString(identity, "skillsSha256")),
                Sources = ReadSources(root.GetProperty("sources")),
            };
            Validate(result, true);
            return result with { Sources = Array.AsReadOnly(result.Sources.OrderBy(static source => source.LogicalId, StringComparer.Ordinal).ToArray()) };
        }
        catch (LegacyMigrationException) { throw; }
        catch (JsonException exception) { throw new LegacyMigrationException("InvalidCutoverPlan", "The cutover plan is not strict JSON.", exception); }
    }

    internal LegacyValidationContext LoadValidatedCatalogs()
    {
        LegacyValidationContext context = LegacyCatalogLoader.Load(ItemsCatalog.Path, QuestsCatalog.Path, SkillsCatalog.Path);
        if (!string.Equals(context.Identity.ItemsSha256, ItemsCatalog.RawSha256, StringComparison.Ordinal) ||
            !string.Equals(context.Identity.QuestsSha256, QuestsCatalog.RawSha256, StringComparison.Ordinal) ||
            !string.Equals(context.Identity.SkillsSha256, SkillsCatalog.RawSha256, StringComparison.Ordinal) ||
            context.Identity != CatalogIdentity)
            throw new LegacyMigrationException("CatalogChanged", "The catalog bytes differ from the reviewed cutover plan.");
        return context;
    }

    internal static string ComputeHash(CutoverPlanArtifact artifact)
    {
        Validate(artifact, false);
        using var stream = new MemoryStream();
        WriteString(stream, "progress-cutover-plan-v1"); WriteInt32(stream, artifact.Version);
        WriteString(stream, artifact.OperationId.ToString("D")); WriteString(stream, artifact.TargetIdentitySha256); WriteString(stream, artifact.BatchManifestSha256);
        WriteCatalog(stream, artifact.ItemsCatalog); WriteCatalog(stream, artifact.QuestsCatalog); WriteCatalog(stream, artifact.SkillsCatalog);
        WriteString(stream, artifact.CatalogIdentity.ItemsSha256); WriteString(stream, artifact.CatalogIdentity.QuestsSha256); WriteString(stream, artifact.CatalogIdentity.SkillsSha256);
        CutoverPlanSource[] sources = artifact.Sources.OrderBy(static source => source.LogicalId, StringComparer.Ordinal).ToArray();
        WriteInt32(stream, sources.Length);
        foreach (CutoverPlanSource source in sources)
        { WriteString(stream, source.LogicalId); WriteString(stream, source.StoreKind); WriteString(stream, source.ConnectionReference); WriteString(stream, source.SourceIdentitySha256); WriteString(stream, source.SourceManifestSha256); WriteString(stream, source.PlanSha256); }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    private static CutoverCatalogReference ReadCatalog(JsonElement element)
    { RequireObject(element, ["path", "rawSha256"]); return new CutoverCatalogReference(ReadString(element, "path"), ReadString(element, "rawSha256")); }
    private static IReadOnlyList<CutoverPlanSource> ReadSources(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 1 or > 32) throw Invalid("The source count is invalid.");
        var result = new List<CutoverPlanSource>(array.GetArrayLength());
        foreach (JsonElement value in array.EnumerateArray())
        { RequireObject(value, ["logicalId", "storeKind", "connectionReference", "sourceIdentitySha256", "sourceManifestSha256", "planSha256"]); result.Add(new CutoverPlanSource(ReadString(value,"logicalId"),ReadString(value,"storeKind"),ReadString(value,"connectionReference"),ReadString(value,"sourceIdentitySha256"),ReadString(value,"sourceManifestSha256"),ReadString(value,"planSha256"))); }
        return result.ToArray();
    }
    private static void Validate(CutoverPlanArtifact value, bool verifyHash)
    {
        if (value.Version != ProtocolVersion || value.OperationId == Guid.Empty) throw Invalid("The protocol version or operation id is invalid.");
        ValidateHash(value.TargetIdentitySha256); ValidateHash(value.BatchManifestSha256); ValidateCatalog(value.ItemsCatalog); ValidateCatalog(value.QuestsCatalog); ValidateCatalog(value.SkillsCatalog);
        ValidateHash(value.CatalogIdentity.ItemsSha256); ValidateHash(value.CatalogIdentity.QuestsSha256); ValidateHash(value.CatalogIdentity.SkillsSha256);
        if (value.Sources.Count is < 1 or > 32) throw Invalid("The source count is invalid.");
        var ids=new HashSet<string>(StringComparer.Ordinal); var stores=new HashSet<string>(StringComparer.Ordinal); var physical=new HashSet<string>(StringComparer.Ordinal);
        foreach (CutoverPlanSource source in value.Sources)
        { ValidateString(source.LogicalId); if (!ids.Add(source.LogicalId)) throw Invalid("Source logical IDs must be unique."); if (source.StoreKind is not ("sqlite" or "postgres")) throw Invalid("The source store kind is invalid."); ValidateString(source.ConnectionReference); if (!stores.Add(source.StoreKind+"\0"+source.ConnectionReference)) throw Invalid("A source store is duplicated."); if (source.StoreKind=="sqlite") ValidatePath(source.ConnectionReference); else if (!EnvironmentName.IsMatch(source.ConnectionReference)) throw Invalid("A PostgreSQL source must use an environment variable reference."); ValidateHash(source.SourceIdentitySha256); if (!physical.Add(source.SourceIdentitySha256)) throw Invalid("Source physical identities must be unique."); ValidateHash(source.SourceManifestSha256); ValidateHash(source.PlanSha256); }
        if (verifyHash) { ValidateHash(value.CutoverPlanSha256); if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(value.CutoverPlanSha256), Convert.FromHexString(ComputeHash(value)))) throw new LegacyMigrationException("CutoverPlanHashMismatch", "The cutover plan hash does not match its semantic fields."); }
    }
    private static void RequireObject(JsonElement value, IReadOnlyList<string> fields) { if(value.ValueKind!=JsonValueKind.Object) throw Invalid("A plan object is invalid."); var remaining=new HashSet<string>(fields,StringComparer.Ordinal); foreach(JsonProperty property in value.EnumerateObject()) if(!remaining.Remove(property.Name)) throw Invalid("A plan contains an unknown or duplicate field."); if(remaining.Count!=0) throw Invalid("A plan field is missing."); }
    private static string ReadString(JsonElement value,string name) { JsonElement field=value.GetProperty(name); if(field.ValueKind!=JsonValueKind.String) throw Invalid("A plan string is invalid."); string result=field.GetString()??throw Invalid("A plan string is null."); ValidateString(result); return result; }
    private static int ReadInt(JsonElement value,string name) { JsonElement field=value.GetProperty(name); return field.ValueKind==JsonValueKind.Number && field.TryGetInt32(out int result)?result:throw Invalid("A plan integer is invalid."); }
    private static void ValidateCatalog(CutoverCatalogReference value){ ValidatePath(value.Path); ValidateHash(value.RawSha256); }
    private static void ValidatePath(string value){ ValidateString(value); try { if(!Path.IsPathFullyQualified(value)||!string.Equals(value,Path.GetFullPath(value),StringComparison.OrdinalIgnoreCase)) throw Invalid("A path must be normalized and absolute."); } catch (LegacyMigrationException) { throw; } catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { throw Invalid("A path is invalid."); } }
    private static void ValidateString(string value){ if(string.IsNullOrWhiteSpace(value)||Encoding.UTF8.GetByteCount(value)>MaximumStringBytes) throw Invalid("A plan string exceeds the supported bound."); }
    private static void ValidateHash(string value){ if(value.Length!=64||value.Any(static c=>!((c is>='0'and<='9')||(c is>='a'and<='f')))) throw Invalid("A plan hash is invalid."); }
    private static void WriteCatalog(Stream stream,CutoverCatalogReference value){WriteString(stream,value.Path);WriteString(stream,value.RawSha256);} private static void WriteString(Stream stream,string value){byte[] bytes=Encoding.UTF8.GetBytes(value);WriteInt32(stream,bytes.Length);stream.Write(bytes);} private static void WriteInt32(Stream stream,int value){Span<byte> bytes=stackalloc byte[4];BinaryPrimitives.WriteInt32BigEndian(bytes,value);stream.Write(bytes);} private static LegacyMigrationException Invalid(string message)=>new("InvalidCutoverPlan",message);
}


internal sealed class CutoverArtifactExecutionContext : IAsyncDisposable
{
    private readonly IReadOnlyList<ILegacyProgressReader> _readers;

    internal CutoverArtifactExecutionContext(
        CutoverOperationClaim claim,
        LegacyValidationContext validation,
        IReadOnlyList<CutoverCoordinatorSource> coordinatorSources,
        IReadOnlyList<CanonicalImportSource> importSources,
        IReadOnlyList<ILegacyProgressReader> readers)
        => (Claim, Validation, CoordinatorSources, ImportSources, _readers) = (claim, validation, coordinatorSources, importSources, readers);

    internal CutoverOperationClaim Claim { get; }
    internal LegacyValidationContext Validation { get; }
    internal IReadOnlyList<CutoverCoordinatorSource> CoordinatorSources { get; }
    internal IReadOnlyList<CanonicalImportSource> ImportSources { get; }

    public async ValueTask DisposeAsync()
    {
        foreach (ILegacyProgressReader reader in _readers)
            await reader.DisposeAsync();
    }
}

internal static class CutoverPlanArtifactFactory
{
    internal static CutoverArtifactExecutionContext Create(CutoverPlanArtifact artifact)
    {
        LegacyValidationContext validation = artifact.LoadValidatedCatalogs();
        var claim = new CutoverOperationClaim(artifact.OperationId, artifact.TargetIdentitySha256, artifact.BatchManifestSha256, artifact.CutoverPlanSha256);
        claim.Validate();
        var coordinators = new List<CutoverCoordinatorSource>(artifact.Sources.Count);
        var imports = new List<CanonicalImportSource>(artifact.Sources.Count);
        var readers = new List<ILegacyProgressReader>(artifact.Sources.Count);
        try
        {
            foreach (CutoverPlanSource source in artifact.Sources)
            {
                string resolved = ResolveSource(source);
                ILegacyProgressReader reader = source.StoreKind == "sqlite"
                    ? new SqliteLegacyProgressReader(resolved)
                    : new PostgresLegacyProgressReader(resolved);
                readers.Add(reader);
                LegacySourceFenceOwner owner = new(artifact.OperationId, artifact.CutoverPlanSha256, source.LogicalId,
                    source.SourceIdentitySha256, source.SourceManifestSha256, source.PlanSha256);
                var reviewer = new ArtifactFenceReviewer(source, validation, resolved);
                LegacySourceFence fence = source.StoreKind == "sqlite" ? LegacySourceFence.ForSqlite(resolved) : LegacySourceFence.ForPostgres(resolved);
                var fenceContext = new LegacySourceFenceContext(owner, reviewer);
                coordinators.Add(new CutoverCoordinatorSource(fence, fenceContext));
                imports.Add(new CanonicalImportSource(reader, source.SourceIdentitySha256, source.SourceManifestSha256, source.PlanSha256, source.LogicalId, fence, fenceContext));
            }
            return new CutoverArtifactExecutionContext(claim, validation, coordinators, imports, readers);
        }
        catch
        {
            foreach (ILegacyProgressReader reader in readers)
                reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    private static string ResolveSource(CutoverPlanSource source)
    {
        if (source.StoreKind == "sqlite") return source.ConnectionReference;
        string? value = Environment.GetEnvironmentVariable(source.ConnectionReference);
        if (string.IsNullOrWhiteSpace(value))
            throw new LegacyMigrationException("MissingPostgresConnection", "A PostgreSQL source environment variable is missing.");
        return value;
    }

    private sealed class ArtifactFenceReviewer(CutoverPlanSource source, LegacyValidationContext validation, string resolved) : ILegacySourceFenceReviewer
    {
        public async Task<LegacySourceFenceReview> RebuildAfterFenceAsync(CancellationToken cancellationToken)
        {
            await using ILegacyProgressReader reader = source.StoreKind == "sqlite"
                ? new SqliteLegacyProgressReader(resolved)
                : new PostgresLegacyProgressReader(resolved);
            IReadOnlyList<LegacyStoredRecord> records = await reader.ReadAllAsync(new LegacyReadLimits(), cancellationToken);
            LegacyInspectionReport report = LegacyManifestBuilder.Build("dry-run", reader.SourceKind, reader.SourceIdentitySha256, records, validation.Validator, validation.Identity);
            if (!report.Passed || report.PlanSha256 is null)
                throw new LegacyMigrationException("LegacyValidationFailed", "A post-fence source review failed canonical validation.");
            return new LegacySourceFenceReview(report.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256);
        }
    }
}
