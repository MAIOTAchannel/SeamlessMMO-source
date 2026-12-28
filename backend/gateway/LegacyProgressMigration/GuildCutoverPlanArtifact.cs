using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Seamless.LegacyProgress;

internal sealed record GuildCutoverPlanSource(string LogicalId, string StoreKind, string ConnectionReference, string SourceIdentitySha256, string GuildSourceManifestSha256);

/// <summary>Strict, secret-free guild plan bound to one reviewed player cutover artifact.</summary>
internal sealed record GuildCutoverPlanArtifact
{
    internal const int ProtocolVersion = 1;
    internal const int MaximumArtifactBytes = 1_048_576;
    internal const string RequiredV3Fingerprint = "ddae988c394f39ada7d369948d833280d110e768c59aeb3d94c08e81c0f51c6f";
    private const int MaximumStringBytes = 4_096;
    private static readonly Regex EnvironmentName = new("^[A-Z][A-Z0-9_]{0,127}$", RegexOptions.CultureInvariant);

    internal required int Version { get; init; }
    internal required Guid GuildOperationId { get; init; }
    internal required Guid ParentPlayerOperationId { get; init; }
    internal required string ParentPlayerCutoverPlanSha256 { get; init; }
    internal required string TargetIdentitySha256 { get; init; }
    internal required string RequiredCanonicalV3Fingerprint { get; init; }
    internal required string GuildBatchManifestSha256 { get; init; }
    internal required string GuildPlanSha256 { get; init; }
    internal required IReadOnlyList<GuildCutoverPlanSource> Sources { get; init; }

    internal static GuildCutoverPlanArtifact Create(Guid guildOperationId, CutoverPlanArtifact parent, string guildBatchManifestSha256, IReadOnlyList<GuildCutoverPlanSource> sources)
    {
        ArgumentNullException.ThrowIfNull(parent);
        var result = new GuildCutoverPlanArtifact
        {
            Version = ProtocolVersion, GuildOperationId = guildOperationId, ParentPlayerOperationId = parent.OperationId,
            ParentPlayerCutoverPlanSha256 = parent.CutoverPlanSha256, TargetIdentitySha256 = parent.TargetIdentitySha256,
            RequiredCanonicalV3Fingerprint = RequiredV3Fingerprint, GuildBatchManifestSha256 = guildBatchManifestSha256,
            GuildPlanSha256 = new string('0', 64), Sources = Freeze(sources),
        };
        Validate(result, false); ValidateParentBinding(result, parent);
        return result with { GuildPlanSha256 = ComputeHash(result) };
    }

    internal static async Task<GuildCutoverPlanArtifact> LoadAsync(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path)) throw Invalid("A guild cutover plan path is required.");
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is < 1 or > MaximumArtifactBytes) throw Invalid("The guild cutover plan exceeds the supported size.");
            byte[] bytes = new byte[checked((int)stream.Length)]; await stream.ReadExactlyAsync(bytes, cancellationToken);
            if (await stream.ReadAsync(new byte[1], cancellationToken) != 0) throw Invalid("The guild cutover plan changed while it was read.");
            return ParseUtf8(bytes);
        }
        catch (LegacyMigrationException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { throw new LegacyMigrationException("InvalidGuildCutoverPlan", "The guild cutover plan could not be read.", exception); }
    }

    internal static async Task<(CutoverPlanArtifact Parent, GuildCutoverPlanArtifact Guild)> LoadBoundAsync(string parentPath, string guildPath, CancellationToken cancellationToken)
    {
        CutoverPlanArtifact parent = await CutoverPlanArtifact.LoadAsync(parentPath, cancellationToken);
        GuildCutoverPlanArtifact guild = await LoadAsync(guildPath, cancellationToken);
        ValidateParentBinding(guild, parent);
        return (parent, guild);
    }

    internal static GuildCutoverPlanArtifact ParseUtf8(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumArtifactBytes) throw Invalid("The guild cutover plan exceeds the supported size.");
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 12 });
            JsonElement root = document.RootElement;
            RequireObject(root, ["protocolVersion", "guildOperationId", "parentPlayerOperationId", "parentPlayerCutoverPlanSha256", "targetIdentitySha256", "requiredCanonicalV3Fingerprint", "guildBatchManifestSha256", "guildPlanSha256", "sources"]);
            var result = new GuildCutoverPlanArtifact
            {
                Version = ReadInt(root, "protocolVersion"), GuildOperationId = ReadGuid(root, "guildOperationId"), ParentPlayerOperationId = ReadGuid(root, "parentPlayerOperationId"),
                ParentPlayerCutoverPlanSha256 = ReadString(root, "parentPlayerCutoverPlanSha256"), TargetIdentitySha256 = ReadString(root, "targetIdentitySha256"),
                RequiredCanonicalV3Fingerprint = ReadString(root, "requiredCanonicalV3Fingerprint"), GuildBatchManifestSha256 = ReadString(root, "guildBatchManifestSha256"), GuildPlanSha256 = ReadString(root, "guildPlanSha256"), Sources = ReadSources(root.GetProperty("sources")),
            };
            Validate(result, true); return result with { Sources = Freeze(result.Sources) };
        }
        catch (LegacyMigrationException) { throw; }
        catch (JsonException exception) { throw new LegacyMigrationException("InvalidGuildCutoverPlan", "The guild cutover plan is not strict JSON.", exception); }
    }

    internal static void ValidateParentBinding(GuildCutoverPlanArtifact guild, CutoverPlanArtifact parent)
    {
        Validate(guild, false); ArgumentNullException.ThrowIfNull(parent);
        if (guild.ParentPlayerOperationId != parent.OperationId || !Same(guild.ParentPlayerCutoverPlanSha256, parent.CutoverPlanSha256) || !Same(guild.TargetIdentitySha256, parent.TargetIdentitySha256) || guild.Sources.Count != parent.Sources.Count)
            throw new LegacyMigrationException("GuildParentBindingConflict", "The guild artifact does not bind the reviewed player artifact.");
        for (int index = 0; index < guild.Sources.Count; index++)
        {
            GuildCutoverPlanSource child = guild.Sources[index]; CutoverPlanSource player = parent.Sources[index];
            if (!Same(child.LogicalId, player.LogicalId) || !Same(child.StoreKind, player.StoreKind) || !Same(child.ConnectionReference, player.ConnectionReference) || !Same(child.SourceIdentitySha256, player.SourceIdentitySha256))
                throw new LegacyMigrationException("GuildParentBindingConflict", "A guild source tuple differs from the reviewed player artifact.");
        }
    }

    internal static string ComputeHash(GuildCutoverPlanArtifact artifact)
    {
        Validate(artifact, false); using var stream = new MemoryStream();
        Write(stream, "guild-cutover-plan-v1"); WriteInt(stream, artifact.Version); Write(stream, artifact.GuildOperationId.ToString("D")); Write(stream, artifact.ParentPlayerOperationId.ToString("D"));
        Write(stream, artifact.ParentPlayerCutoverPlanSha256); Write(stream, artifact.TargetIdentitySha256); Write(stream, artifact.RequiredCanonicalV3Fingerprint); Write(stream, artifact.GuildBatchManifestSha256);
        WriteInt(stream, artifact.Sources.Count);
        foreach (GuildCutoverPlanSource source in artifact.Sources) { Write(stream, source.LogicalId); Write(stream, source.StoreKind); Write(stream, source.ConnectionReference); Write(stream, source.SourceIdentitySha256); Write(stream, source.GuildSourceManifestSha256); }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    private static IReadOnlyList<GuildCutoverPlanSource> Freeze(IReadOnlyList<GuildCutoverPlanSource>? sources)
        => sources is null ? throw Invalid("A source list is required.") : Array.AsReadOnly(sources.ToArray());
    private static IReadOnlyList<GuildCutoverPlanSource> ReadSources(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 1 or > 32) throw Invalid("The source count is invalid.");
        var result = new List<GuildCutoverPlanSource>(array.GetArrayLength());
        foreach (JsonElement item in array.EnumerateArray()) { RequireObject(item, ["logicalId", "storeKind", "connectionReference", "sourceIdentitySha256", "guildSourceManifestSha256"]); result.Add(new(ReadString(item, "logicalId"), ReadString(item, "storeKind"), ReadString(item, "connectionReference"), ReadString(item, "sourceIdentitySha256"), ReadString(item, "guildSourceManifestSha256"))); }
        return result;
    }
    private static void Validate(GuildCutoverPlanArtifact value, bool verifyHash)
    {
        if (value.Version != ProtocolVersion || value.GuildOperationId == Guid.Empty || value.ParentPlayerOperationId == Guid.Empty || value.RequiredCanonicalV3Fingerprint != RequiredV3Fingerprint) throw Invalid("The guild protocol binding is invalid.");
        ValidateHash(value.ParentPlayerCutoverPlanSha256); ValidateHash(value.TargetIdentitySha256); ValidateHash(value.GuildBatchManifestSha256);
        if (value.Sources.Count is < 1 or > 32) throw Invalid("The source count is invalid.");
        var logical = new HashSet<string>(StringComparer.Ordinal); var connections = new HashSet<string>(StringComparer.Ordinal); var physical = new HashSet<string>(StringComparer.Ordinal);
        foreach (GuildCutoverPlanSource source in value.Sources)
        {
            ValidateString(source.LogicalId); if (!logical.Add(source.LogicalId)) throw Invalid("Source logical IDs must be unique.");
            if (source.StoreKind is not ("sqlite" or "postgres")) throw Invalid("The source store kind is invalid."); ValidateString(source.ConnectionReference);
            string connection = source.StoreKind == "sqlite" ? NormalizePath(source.ConnectionReference) : ValidateEnvironment(source.ConnectionReference);
            if (!connections.Add(source.StoreKind + "\0" + connection)) throw Invalid("A source connection alias is duplicated.");
            ValidateHash(source.SourceIdentitySha256); if (!physical.Add(source.SourceIdentitySha256)) throw Invalid("A source physical identity is duplicated."); ValidateHash(source.GuildSourceManifestSha256);
        }
        if (verifyHash) { ValidateHash(value.GuildPlanSha256); if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(value.GuildPlanSha256), Convert.FromHexString(ComputeHash(value)))) throw new LegacyMigrationException("GuildPlanHashMismatch", "The guild plan hash does not match its semantic fields."); }
    }
    private static void RequireObject(JsonElement value, IReadOnlyList<string> fields) { if (value.ValueKind != JsonValueKind.Object) throw Invalid("A guild plan object is invalid."); var remaining = new HashSet<string>(fields, StringComparer.Ordinal); foreach (JsonProperty property in value.EnumerateObject()) if (!remaining.Remove(property.Name)) throw Invalid("A guild plan contains an unknown or duplicate field."); if (remaining.Count != 0) throw Invalid("A guild plan field is missing."); }
    private static string ReadString(JsonElement root, string name) { JsonElement value = root.GetProperty(name); if (value.ValueKind != JsonValueKind.String) throw Invalid("A guild plan string is invalid."); string result = value.GetString() ?? throw Invalid("A guild plan string is null."); ValidateString(result); return result; }
    private static int ReadInt(JsonElement root, string name) { JsonElement value = root.GetProperty(name); return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result) ? result : throw Invalid("A guild plan integer is invalid."); }
    private static Guid ReadGuid(JsonElement root, string name) { string value = ReadString(root, name); return Guid.TryParseExact(value, "D", out Guid result) && result != Guid.Empty && value == result.ToString("D") ? result : throw Invalid("A guild plan UUID is invalid."); }
    private static string NormalizePath(string value) { ValidateString(value); try { string result = Path.GetFullPath(value); if (!Path.IsPathFullyQualified(value) || !string.Equals(value, result, StringComparison.OrdinalIgnoreCase)) throw Invalid("A SQLite path must be normalized and absolute."); return OperatingSystem.IsWindows() ? result.ToUpperInvariant() : result; } catch (LegacyMigrationException) { throw; } catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { throw Invalid("A SQLite path is invalid."); } }
    private static string ValidateEnvironment(string value) { if (!EnvironmentName.IsMatch(value)) throw Invalid("A PostgreSQL source must use an environment variable reference."); return value; }
    private static void ValidateString(string value) { if (string.IsNullOrWhiteSpace(value) || Encoding.UTF8.GetByteCount(value) > MaximumStringBytes) throw Invalid("A guild plan string exceeds the supported bound."); }
    private static void ValidateHash(string value) { if (value.Length != 64 || value.Any(static c => !((c is >= '0' and <= '9') || (c is >= 'a' and <= 'f')))) throw Invalid("A guild plan hash is invalid."); }
    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.Ordinal);
    private static void Write(Stream stream, string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); WriteInt(stream, bytes.Length); stream.Write(bytes); }
    private static void WriteInt(Stream stream, int value) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(bytes, value); stream.Write(bytes); }
    private static LegacyMigrationException Invalid(string message) => new("InvalidGuildCutoverPlan", message);
}

/// <summary>Owns the parent and guild readers for one bound guild command.</summary>
internal sealed class GuildCutoverArtifactExecutionContext : IAsyncDisposable
{
    private readonly CutoverArtifactExecutionContext _parent;
    private readonly IReadOnlyList<ILegacyGuildReader> _guildReaders;

    internal GuildCutoverArtifactExecutionContext(
        CutoverPlanArtifact parentArtifact,
        GuildCutoverPlanArtifact guildArtifact,
        CutoverArtifactExecutionContext parent,
        IReadOnlyList<GuildCutoverCoordinatorSource> coordinatorSources,
        IReadOnlyList<CanonicalGuildImporterSource> importerSources,
        IReadOnlyList<ILegacyGuildReader> guildReaders)
        => (ParentArtifact, GuildArtifact, _parent, CoordinatorSources, ImporterSources, _guildReaders) =
            (parentArtifact, guildArtifact, parent, coordinatorSources, importerSources, guildReaders);

    internal CutoverPlanArtifact ParentArtifact { get; }
    internal GuildCutoverPlanArtifact GuildArtifact { get; }
    internal IReadOnlyList<GuildCutoverCoordinatorSource> CoordinatorSources { get; }
    internal IReadOnlyList<CanonicalGuildImporterSource> ImporterSources { get; }

    public async ValueTask DisposeAsync()
    {
        foreach (ILegacyGuildReader reader in _guildReaders)
            await reader.DisposeAsync();
        await _parent.DisposeAsync();
    }
}

/// <summary>Builds ordered guild fencing/import bindings from bound reviewed artifacts.</summary>
internal static class GuildCutoverPlanArtifactFactory
{
    internal static GuildCutoverArtifactExecutionContext Create(CutoverPlanArtifact parentArtifact, GuildCutoverPlanArtifact guildArtifact)
    {
        GuildCutoverPlanArtifact.ValidateParentBinding(guildArtifact, parentArtifact);
        CutoverArtifactExecutionContext parent = CutoverPlanArtifactFactory.Create(parentArtifact);
        var coordinators = new List<GuildCutoverCoordinatorSource>(guildArtifact.Sources.Count);
        var importers = new List<CanonicalGuildImporterSource>(guildArtifact.Sources.Count);
        var readers = new List<ILegacyGuildReader>(guildArtifact.Sources.Count);
        try
        {
            for (int index = 0; index < guildArtifact.Sources.Count; index++)
            {
                GuildCutoverPlanSource guildSource = guildArtifact.Sources[index];
                CanonicalImportSource parentSource = parent.ImportSources[index];
                CutoverCoordinatorSource parentCoordinator = parent.CoordinatorSources[index];
                string resolved = ResolveSource(guildSource);
                ILegacyGuildReader reader = guildSource.StoreKind == "sqlite"
                    ? new SqliteLegacyGuildReader(resolved)
                    : new PostgresLegacyGuildReader(resolved);
                readers.Add(reader);
                var owner = new LegacyGuildSourceFenceOwner(
                    guildArtifact.GuildOperationId,
                    guildArtifact.GuildPlanSha256,
                    parentCoordinator.FenceContext.Owner,
                    guildSource.GuildSourceManifestSha256);
                LegacyGuildSourceFence fence = guildSource.StoreKind == "sqlite"
                    ? LegacyGuildSourceFence.ForSqlite(resolved)
                    : LegacyGuildSourceFence.ForPostgres(resolved);
                var context = new LegacyGuildSourceFenceContext(owner, reader, new LegacyReadLimits());
                coordinators.Add(new GuildCutoverCoordinatorSource(parentCoordinator.Fence, parentCoordinator.FenceContext, fence, context));
                importers.Add(new CanonicalGuildImporterSource(parentSource, fence, context));
            }
            return new GuildCutoverArtifactExecutionContext(parentArtifact, guildArtifact, parent, coordinators, importers, readers);
        }
        catch
        {
            foreach (ILegacyGuildReader reader in readers)
                reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
            parent.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    private static string ResolveSource(GuildCutoverPlanSource source)
    {
        if (source.StoreKind == "sqlite") return source.ConnectionReference;
        string? value = Environment.GetEnvironmentVariable(source.ConnectionReference);
        if (string.IsNullOrWhiteSpace(value))
            throw new LegacyMigrationException("MissingPostgresConnection", "A PostgreSQL source environment variable is missing.");
        return value;
    }
}
